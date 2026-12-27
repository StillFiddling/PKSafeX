using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Views;
using AndroidX.Core.View;
using PKHeX.Mobile.Platforms.Android;
using PKHeX.Mobile.Services;

namespace PKHeX.Mobile;

[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges =
        ConfigChanges.ScreenSize |
        ConfigChanges.Orientation |
        ConfigChanges.UiMode |
        ConfigChanges.ScreenLayout |
        ConfigChanges.SmallestScreenSize |
        ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    public const int RequestPickDirectory = 9001;

    /// <summary>
    /// 主窗口（上屏）的 Activity 实例。方向设置只允许作用在这里：
    /// 双屏时下屏是另一个 Activity（BottomDisplayActivity），方向绝不能写错到它身上。
    /// </summary>
    internal static MainActivity? Current { get; private set; }

    protected override void OnCreate(Android.OS.Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Current = this;
        // 音量键明确调「媒体音量」，避免个别 ROM 默认落到铃身上，看着像按了没反应
        VolumeControlStream = Android.Media.Stream.Music;
        // 屏幕方向由设置页的三态开关决定（默认跟随系统），这里只负责按偏好应用一次
        ScreenOrientationService.ApplySaved();
        // 边到边只在这里设一次。SetDecorFitsSystemWindows(false) 在 Android 11+ 内部会
        // requestApplyInsets()，触发整棵视图树重新分发 insets（等于整页重排一帧）。
        // 以前它写在 SetImmersiveMode() 里、而后者每次窗口聚焦都会调一次，结果就是
        // 冷启动首帧已经画好又被重排：表现为首页顶部标牌"闪一下"（画面消失一帧又回来）。
        WindowCompat.SetDecorFitsSystemWindows(Window, false);
        SetImmersiveMode();
        // 等 Shell 自己的返回回调注册完成后再加，保证我们排在最前面（后注册优先）
        Window?.DecorView?.Post(InstallBackCallback);

        // 真双屏：副屏窗口要在主屏首帧之前拉起来（晚了主屏会停在启动图不刷新）。
        // 没副屏时 Show 内部自己判空返回，所以这里不需要前置条件。
        Window?.DecorView?.Post(() =>
        {
            Services.BottomScreen.Show();
            ApplyImeTargetPolicy();
        });
    }

    /// <summary>
    /// 双屏时上屏窗口永远不做输入法目标（FLAG_ALT_FOCUSABLE_IM）。
    ///
    /// 为什么必须这样做：Android 输入法只服务「当前 IME 客户端窗口」。上屏窗口只要拿到
    /// 窗口焦点（哪怕整棵视图树没有任何可聚焦输入框），根视图就会被注册成输入法客户端
    /// （dumpsys 里 mServedView=上屏根视图、mCurTokenDisplayId=0），此后下屏无论怎么
    /// Focus/ShowSoftInput 都弹不出键盘。把 Entry 设为不可聚焦只能防「控件抢焦点」，
    /// 防不了「窗口抢 IME 客户端」。加上这个标志后上屏窗口不参与输入法交互，
    /// IME 客户端固定留在下屏，键盘（含中文候选栏）只会出现在下屏。
    /// 单屏时清掉标志，系统键盘行为完全不变。
    /// </summary>
    internal void ApplyImeTargetPolicy()
    {
        try
        {
            if (Window is null) return;
            if (Services.BottomScreen.IsRealDual)
                Window.AddFlags(WindowManagerFlags.AltFocusableIm);
            else
                Window.ClearFlags(WindowManagerFlags.AltFocusableIm);
        }
        catch { }
    }

    protected override void OnStop()
    {
        base.OnStop();
        // 退后台/锁屏时摇杆可能还推着：先补一次 Up 再停连发，回来不会有残留
        ReleaseStickRepeat();
        // 箱内整理只改内存，进后台时页面不会走 OnDisappearing：这里把未落盘的整理落成快照，
        // 回来（或被系统杀进程后再打开）时按指纹静默写回或提示，避免整段整理丢失。
        PendingSaveJournal.Capture();
    }

    protected override void OnDestroy()
    {
        // 只是清引用，别让旧实例挡着新实例（旋转/重建时会换 Activity）
        if (ReferenceEquals(Current, this)) Current = null;
        base.OnDestroy();
    }

    /// <summary>
    /// Strips the Android focus highlight from every RecyclerView in the window.
    /// We intercept all gamepad keys at DispatchKeyEvent so view focus is unused.
    /// Posted to the main looper so it runs after MAUI inflates its content.
    /// </summary>
    private void DisableRecyclerViewFocusHighlight()
    {
        Window?.DecorView?.Post(() =>
        {
            StripFocusFromGroup(Window.DecorView as Android.Views.ViewGroup);
        });
    }

    private static void StripFocusFromGroup(Android.Views.ViewGroup? group)
    {
        if (group is null) return;
        for (int i = 0; i < group.ChildCount; i++)
        {
            var child = group.GetChildAt(i);
            if (child is AndroidX.RecyclerView.Widget.RecyclerView rv)
            {
                rv.Focusable = false;
                rv.FocusableInTouchMode = false;
                // Block focus from ever reaching item views inside the RecyclerView —
                // this is the definitive kill for the orange selection ring.
                rv.DescendantFocusability = Android.Views.DescendantFocusability.BlockDescendants;
            }
            else if (child is Android.Views.ViewGroup vg)
            {
                StripFocusFromGroup(vg);
            }
        }
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (!hasFocus) return;
        SetImmersiveMode();
        // 副屏可能比主屏晚就绪：每次拿焦点都按当前双屏状态补一次 IME 目标策略
        ApplyImeTargetPolicy();
        // Re-run every time the window gains focus so RecyclerViews created
        // after navigation (lazy page inflation) are also caught.
        DisableRecyclerViewFocusHighlight();
        // 回到前台处理进后台时留下的整理快照。必须等到窗口真正拿到焦点：
        // Activity.OnResume 返回时窗口还没就绪，那一刻弹 ActionSheet 会被系统丢掉
        // （表现就是"切回不弹、退页面再进才弹"）。延迟 300ms 让页面先完成恢复。
        Window?.DecorView?.PostDelayed(() => PendingSaveJournal.OnAppResumed(), 300);
    }

    private void SetImmersiveMode()
    {
        if (Window?.DecorView is null) return;
        var ctrl = WindowCompat.GetInsetsController(Window, Window.DecorView);
        if (ctrl is null) return;

        // 只在系统栏确实可见时才隐藏。Hide() 同样会让系统重新分发一次 insets，
        // 已经藏好了还每次聚焦都再调一遍，等于每次回前台都把首帧重排掉。
        // 仍保留调用是为了应对"某些 ROM 切出时会自己把状态栏恢复回来"。
        var mask = WindowInsetsCompat.Type.StatusBars() | WindowInsetsCompat.Type.NavigationBars();
        var insets = ViewCompat.GetRootWindowInsets(Window.DecorView);
        if (insets is null || insets.IsVisible(mask))
            ctrl.Hide(mask);

        ctrl.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
    }


    public const int RequestPickFile      = 9002;
    public static event Action<Android.Net.Uri?>? DirectoryPickResult;
    public static event Action<Android.Net.Uri?>? FilePickResult;

    // Previous analog axis positions for edge detection
    private float _prevHatX, _prevHatY;
    private float _prevRX;   // right stick horizontal

    // 扳机（①-01）：只有"不报键码、只报轴"的手柄才需要把轴合成成虚拟 L2/R2
    private float _prevLT = -1f, _prevRT = -1f;
    private long  _lastL2KeyTick, _lastR2KeyTick;      // 手柄自己报过键码就去重
    private long  _lastL2SynthTick, _lastR2SynthTick;  // 合成侧 50ms 去抖
    private bool  _l2KeySeen, _r2KeySeen;              // 粘性：一旦确认有键码，永久关闭该键合成
    private bool  _keyCapProbed;                       // 设备键位能力只探一次

    // 轴诊断（临时，1.3.0 ①-02/①-03 定映射用）：只在设置页打开诊断时记录
    private float _logLT, _logRT, _logBRK, _logGAS;
    private float _logZ, _logRX, _logRZ, _logHatX, _logHatY;
    private long  _lastAxisLogTick;
    private bool  _axisDeviceLogged;

    private const float AxisThreshold = 0.45f;

    // 左摇杆连发用回滞阈值：进入 0.50 / 退出 0.38。
    // 单一阈值在摇杆停在临界值附近时会来回跨线，反而让"左右=改值"的页面连改好几次。
    private const float StickOnThreshold  = 0.50f;
    private const float StickOffThreshold = 0.38f;

    // 左摇杆按住连发（方案 A，2026-12-07）：摇杆推住不动时 Android 不保证持续上报
    // MOVE 事件，所以不靠事件重复，改用主线程定时器自己补发 Dpad 键。
    // 上下左右都连发；同帧只认一个主导轴（幅值大的），斜推不会上下左右乱跳。
    private const int StickRepeatDelayMs    = 320;
    private const int StickRepeatIntervalMs = 90;
    private readonly Android.OS.Handler _stickHandler = new(Android.OS.Looper.MainLooper!);
    private Java.Lang.Runnable? _stickRepeatRunnable;
    private int _stickRepeatAxis;                      // 0 未按住 / 1 水平 / 2 垂直
    private int _stickRepeatDir;                       // -1 负向 / +1 正向
    private Keycode _stickRepeatKey = Keycode.DpadUp;  // 当前连发中的键（松开时要补 Up）
    private string? _stickRepeatRoute;                 // 起连发时的 Shell 路由；页面一变立刻停，避免残留连发打到新页面
    private bool _stickSuppress;                       // 切页后锁住，等摇杆回中才重新响应

    // ── Key events (digital buttons + digital D-pad) ──────────────────────
    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is not null)
        {
            // 音量/静音键一律交回系统，任何页面都不许吞。
            // 之前这里只按 source 判断手柄/摇杆，有些 ROM 会把侧键带上 JOYSTICK 位，
            // 于是音量键被判成手柄键、被 GamepadRouter 无条件消费，表现为按了没反应。
            if (e.KeyCode is Keycode.VolumeUp or Keycode.VolumeDown or Keycode.VolumeMute)
            {
                DiagLog.Add($"[KEY] volume {e.KeyCode} src={(int)e.Source} act={e.Action} -> 交给系统");
                return base.DispatchKeyEvent(e);
            }

            // 返回键必须交给系统 → OnBackPressedDispatcher → QuitConfirmBackCallback。
            // 三键/键盘返回的 Source 是 Keyboard(0x101)，同样带 CLASS_BUTTON 位，
            // 会被下面的手柄判断命中、让 GamepadRouter 按「订阅即吞」吃掉，
            // 表现为按返回键毫无反应（vivo Y200i 反馈）。
            if (e.KeyCode == Keycode.Back)
            {
                DiagLog.Add($"[KEY] back -> 交给系统 src={(int)e.Source} act={e.Action}");
                return base.DispatchKeyEvent(e);
            }

            // 必须按「整个 source 位」精确判定，不能用 != 0。
            // Keyboard(0x101) 与 Gamepad(0x401) 共用低位 0x01，!= 0 会把纯键盘事件判成手柄：
            // 掌机自带软键盘/外接键盘投递的数字、退格被 GamepadRouter 按「订阅即吞」吃掉，
            // 输入框永远收不到（索尔双屏掌机反馈：键盘弹出但数字删不掉也改不了）。
            // src=0x101 & 0x401 = 0x001 ≠ 0x401 → 不再命中；Gamepad(0x401)、Gamepad|Keyboard(0x501) 仍命中。
            if ((e.Source & InputSourceType.Gamepad) == InputSourceType.Gamepad
                || (e.Source & InputSourceType.Joystick) == InputSourceType.Joystick)
            {
                // 记下这只手柄会不会自己报 L2/R2 键码：会报的就不合成虚拟键，避免双触发
                if (e.KeyCode == Keycode.ButtonL2) { _lastL2KeyTick = Environment.TickCount64; _l2KeySeen = true; }
                else if (e.KeyCode == Keycode.ButtonR2) { _lastR2KeyTick = Environment.TickCount64; _r2KeySeen = true; }

                // 长按重复：系统会持续补发 RepeatCount>0 的 Down，页面只判 action==Down，
                // 于是按住 L2/A 就变成连翻页、连环弹窗。这里只放行第一次 Down。
                if (e.Action == KeyEventActions.Down && e.RepeatCount > 0)
                {
                    DiagLog.Add($"[KEY] repeat-drop {e.KeyCode} n={e.RepeatCount}");
                    return true;
                }

                bool handled = GamepadRouter.Dispatch(e.KeyCode, e.Action);
                if (handled)
                    DiagLog.Add($"[KEY] consumed {e.KeyCode} src={(int)e.Source} act={e.Action}");
                else
                    DiagLog.Add($"[KEY] gamepad-no-handler {e.KeyCode} src={(int)e.Source}");
                if (handled) return true;
            }
        }

        return base.DispatchKeyEvent(e);
    }

    // ── 系统返回（含被映射成 BACK 的手柄 B）：首页先提示、再按一次退出 ──
    private void InstallBackCallback()
    {
        try
        {
            var dispatcher = OnBackPressedDispatcher;
            if (dispatcher is null)
            {
                // 用 ?. 会静默跳过，出问题时日志里什么都看不到，这里必须显式判空
                DiagLog.Add("[BACK] dispatcher-null");
                CrashLog.Write("Back.Register", new InvalidOperationException("OnBackPressedDispatcher is null"));
                return;
            }

            dispatcher.AddCallback(this, new QuitConfirmBackCallback(this));
            DiagLog.Add("[BACK] registered");
        }
        catch (Exception ex)
        {
            DiagLog.Add($"[BACK] register-fail {ex.GetType().Name}");
            CrashLog.Write("Back.Register", ex);
        }
    }

    private sealed class QuitConfirmBackCallback : AndroidX.Activity.OnBackPressedCallback
    {
        private readonly MainActivity _activity;
        public QuitConfirmBackCallback(MainActivity activity) : base(true) => _activity = activity;

        private DateTime _lastBack = DateTime.MinValue;


        public override void HandleOnBackPressed()
        {
            DiagLog.Add("[BACK] enter");

            // 防抖：一次按压可能被多处同时处理，600ms 内重复的返回直接忽略
            var now = DateTime.UtcNow;
            var gap = (now - _lastBack).TotalMilliseconds;
            if (gap < 600)
            {
                DiagLog.Add("[BACK] debounce-drop");
                return;
            }
            _lastBack = now;

            // 当前页面若注册了「B 语义」的返回动作（关浮层 / 问是否保存 / 取消移动…），
            // 先交给它处理；它不处理才走下面的默认返回。
            if (Services.BackCoordinator.TryHandle())
            {
                DiagLog.Add("[BACK] consumed-by-page");
                return;
            }

            var shell = Microsoft.Maui.Controls.Shell.Current;
            var page = shell?.CurrentPage;

            // 首页：先提示、再按一次退出
            if (page is PKHeX.Mobile.MainPage main)
            {
                DiagLog.Add("[BACK] mainpage");
                main.GoBackOrQuit();
                return;
            }

            // 其他页面：等同于返回上一页（与页面内 B 键一致），栈底时回首页
            Microsoft.Maui.Controls.Application.Current?.Dispatcher.Dispatch(async () =>
            {
                try
                {
                    var sh = Microsoft.Maui.Controls.Shell.Current;
                    if (sh is null)
                    {
                        DiagLog.Add("[BACK] shell-null");
                        return;
                    }
                    if (sh.Navigation.NavigationStack.Count > 1)
                    {
                        DiagLog.Add($"[BACK] pop stack={sh.Navigation.NavigationStack.Count}");
                        await sh.GoToAsync("..", false);
                        return;
                    }
                    DiagLog.Add("[BACK] go-root");
                    await sh.GoToAsync("//MainPage");
                }
                catch (Exception ex)
                {
                    // 导航失败时不退出应用，留给用户手动操作
                    DiagLog.Add($"[BACK] fail {ex.GetType().Name}");
                    CrashLog.Write("Back", ex);
                }
            });
        }
    }

    // ── Motion events (analog D-pad HAT axis + left stick) ───────────────
    public override bool DispatchGenericMotionEvent(MotionEvent? e)
    {
        // 手柄拔出/断连时系统只发 CANCEL、没有回中帧：把连发收掉。
        // 必须带 source 判断 —— 手指触摸被系统取消时也会发 CANCEL，那种不能停摇杆连发。
        // 不吞事件，继续走下面的逻辑交给系统做自己的清理。
        if (e is not null
            && e.Action == MotionEventActions.Cancel
            && ((e.Source & InputSourceType.Joystick) == InputSourceType.Joystick
                || (e.Source & InputSourceType.Gamepad) == InputSourceType.Gamepad))
            ReleaseStickRepeat();

        if (e is not null
            && e.Action == MotionEventActions.Move
            && ((e.Source & InputSourceType.Joystick) == InputSourceType.Joystick
                || (e.Source & InputSourceType.Gamepad) == InputSourceType.Gamepad))
        {
            // D-pad HAT axis (most gamepads, including many built-in gamepad buttons)
            FireAxis(e.GetAxisValue(Axis.HatX), ref _prevHatX, Keycode.DpadLeft, Keycode.DpadRight);
            FireAxis(e.GetAxisValue(Axis.HatY), ref _prevHatY, Keycode.DpadUp,   Keycode.DpadDown);

            // Left analog stick (for games/devices that route D-pad through stick)
            // 上下左右都走连发版；十字键、HAT 轴仍走 FireAxis，保持单步
            FireLeftStick(e.GetAxisValue(Axis.X), e.GetAxisValue(Axis.Y));

            // Right stick horizontal → box scroll（①-02 实测：Xbox 布局横轴 Z、竖轴 Rz，竖轴不接功能）
            FireRightStick(PickStickAxis(e, Axis.Z, Axis.Rx), ref _prevRX);

            // 扳机 → 虚拟 L2/R2（①-01）：先确认这只手柄会不会自己报 L2/R2 键码，会报就完全不合成
            ProbeTriggerKeys(e);
            if (!_l2KeySeen)
            {
                float lt = Math.Max(e.GetAxisValue(Axis.Ltrigger), e.GetAxisValue(Axis.Brake));
                FireTrigger(lt, ref _prevLT, Keycode.ButtonL2, _lastL2KeyTick, ref _lastL2SynthTick);
            }
            if (!_r2KeySeen)
            {
                float rt = Math.Max(e.GetAxisValue(Axis.Rtrigger), e.GetAxisValue(Axis.Gas));
                FireTrigger(rt, ref _prevRT, Keycode.ButtonR2, _lastR2KeyTick, ref _lastR2SynthTick);
            }

            // 轴诊断：记录扳机/右摇杆实际落在哪根轴上（限流 + 只记变化明显的帧）
            LogAxesIfChanged(e);

            return true;
        }

        return base.DispatchGenericMotionEvent(e);
    }

    /// <summary>
    /// 轴诊断（临时）：把扳机/摇杆在每一根常见轴上的读数打进诊断日志，
    /// 用来确认这只手柄的 L2/R2 是报轴还是报键码、右摇杆横轴是 RX 还是 Z。
    /// 只在"诊断开关已打开"且"有轴明显变化"时记录，并对记录频率限流。
    /// </summary>
    private void LogAxesIfChanged(MotionEvent e)
    {
        if (!DiagLog.Enabled) return;

        float lt  = e.GetAxisValue(Axis.Ltrigger);
        float rt  = e.GetAxisValue(Axis.Rtrigger);
        float brk = e.GetAxisValue(Axis.Brake);
        float gas = e.GetAxisValue(Axis.Gas);
        float z   = e.GetAxisValue(Axis.Z);
        float rx  = e.GetAxisValue(Axis.Rx);
        float rz  = e.GetAxisValue(Axis.Rz);
        float hx  = e.GetAxisValue(Axis.HatX);
        float hy  = e.GetAxisValue(Axis.HatY);

        static bool Near(float a, float b) => Math.Abs(a - b) < 0.15f;
        if (Near(lt, _logLT) && Near(rt, _logRT) && Near(brk, _logBRK) && Near(gas, _logGAS)
            && Near(z, _logZ) && Near(rx, _logRX) && Near(rz, _logRZ)
            && Near(hx, _logHatX) && Near(hy, _logHatY))
            return;

        long now = Environment.TickCount64;
        if (now - _lastAxisLogTick < 120) return;   // 限流：最多约 8 行/秒
        _lastAxisLogTick = now;

        _logLT = lt; _logRT = rt; _logBRK = brk; _logGAS = gas;
        _logZ = z; _logRX = rx; _logRZ = rz; _logHatX = hx; _logHatY = hy;

        if (!_axisDeviceLogged)
        {
            _axisDeviceLogged = true;
            var dev = e.Device;
            DiagLog.Add($"[AXIS] 设备={dev?.Name ?? "?"} vendor={dev?.VendorId ?? -1} product={dev?.ProductId ?? -1} " +
                        $"轴数={dev?.MotionRanges?.Count ?? -1} src={(int)e.Source}");
        }

        DiagLog.Add($"[AXIS] LT={lt:F2} RT={rt:F2} BRK={brk:F2} GAS={gas:F2} " +
                    $"Z={z:F2} RX={rx:F2} RZ={rz:F2} HAT=({hx:F1},{hy:F1})");
    }

    /// <summary>右摇杆翻箱阈值：比方向键高一些，避免轻微晃动就翻页（①-02 定稿 0.7）。</summary>
    private const float StickScrollThreshold = 0.7f;

    /// <summary>
    /// 扳机模拟轴 → 虚拟 L2/R2，只对"不报键码"的手柄生效（调用方已用 _l2KeySeen/_r2KeySeen 拦过）。
    /// 按下阈 0.5、松开阈 0.35（迟滞，防止在阈值附近抖出连发），合成侧 50ms 去抖，
    /// 再加 200ms 键码去重兜底：万一设备能力探测漏判，也不会与真实键码撞成双触发。
    /// </summary>
    private static void FireTrigger(float value, ref float prev, Keycode key,
                                    long lastKeyTick, ref long lastSynthTick)
    {
        const float PressThreshold   = 0.5f;
        const float ReleaseThreshold = 0.35f;

        float p = prev;
        prev = value;

        bool down = value >= PressThreshold && p < PressThreshold;
        bool up   = value <= ReleaseThreshold && p > ReleaseThreshold;
        if (!down && !up) return;

        long now = Environment.TickCount64;
        if (now - lastSynthTick < 50) return;   // 去抖
        if (now - lastKeyTick  < 200) return;   // 手柄会自己报键码，别重复

        lastSynthTick = now;
        GamepadRouter.Dispatch(key, down ? KeyEventActions.Down : KeyEventActions.Up);
    }

    /// <summary>
    /// 只探一次：问设备"你有没有 L2/R2 键位"。声明了键位的，说明它会自己报键码，
    /// 就不要合成，否则一次按压会被当成两次（键码一次 + 轴合成一次）。
    /// 没声明键位的，才走下面的轴合成兜底。
    /// </summary>
    private void ProbeTriggerKeys(MotionEvent e)
    {
        if (_keyCapProbed) return;
        _keyCapProbed = true;
        var dev = e.Device;
        if (dev is null) return;
        _l2KeySeen |= DeviceHasKey(dev, Keycode.ButtonL2);
        _r2KeySeen |= DeviceHasKey(dev, Keycode.ButtonR2);
    }

    /// <summary>设备是否声明了某个键位（HasKeys 返回逐键 bool 数组，个别设备会抛，统一吞掉）。</summary>
    private static bool DeviceHasKey(Android.Views.InputDevice dev, Keycode key)
    {
        try
        {
            var r = dev.HasKeys((int)key);
            return r is { Length: > 0 } && r[0];
        }
        catch { return false; }
    }

    /// <summary>候选摇杆轴取值；量程不含负值的（0~1 的扳机轴）直接当 0，不会被误用。</summary>
    private static float StickCandidate(MotionEvent e, Axis axis)
    {
        var range = e.Device?.GetMotionRange(axis);
        if (range is not null && range.Min > -0.1f) return 0f;
        return e.GetAxisValue(axis);
    }

    /// <summary>在两根候选轴里取绝对值更大的那根，换手柄不用再改代码。</summary>
    private static float PickStickAxis(MotionEvent e, Axis primary, Axis fallback)
    {
        float a = StickCandidate(e, primary);
        float b = StickCandidate(e, fallback);
        return Math.Abs(b) > Math.Abs(a) ? b : a;
    }

    private static void FireRightStick(float value, ref float prev)
    {
        if      (value < -StickScrollThreshold && prev >= -StickScrollThreshold)
            GamepadRouter.DispatchBoxScroll(-1);
        else if (value >  StickScrollThreshold && prev <=  StickScrollThreshold)
            GamepadRouter.DispatchBoxScroll(+1);
        prev = value;
    }

    /// <summary>
    /// Edge-detects an analog axis crossing the threshold and fires the
    /// corresponding D-pad keycode exactly once per crossing.
    /// </summary>
    private static void FireAxis(float value, ref float prev, Keycode neg, Keycode pos)
    {
        if      (value < -AxisThreshold && prev >= -AxisThreshold)
            GamepadRouter.Dispatch(neg, KeyEventActions.Down);
        else if (value >  AxisThreshold && prev <=  AxisThreshold)
            GamepadRouter.Dispatch(pos, KeyEventActions.Down);
        // Release: fire a synthetic Up when the stick returns to centre
        else if (Math.Abs(value) <= AxisThreshold && Math.Abs(prev) > AxisThreshold)
            GamepadRouter.Dispatch(Math.Sign(prev) < 0 ? neg : pos, KeyEventActions.Up);

        prev = value;
    }

    /// <summary>
    /// 左摇杆 → 十字键（带连发）：每帧只认一个主导轴（幅值大的那个），斜推不会上下左右乱跳。
    /// 过阈值立刻发一次，推住则由定时器在首延迟后按间隔补发；回中、换向、换轴都先补 Up 再停。
    /// 十字键（真实 KeyEvent）与 HAT 轴不走这里，仍是单步。
    /// </summary>
    private void FireLeftStick(float x, float y)
    {
        float ax = Math.Abs(x), ay = Math.Abs(y);
        float mag = ax >= ay ? ax : ay;

        // 切页后锁住：必须等摇杆回中才重新响应。
        // 否则按 B 返回时手还推着，摇杆抖一下就会在新页面又走一格。
        if (_stickSuppress)
        {
            if (mag < StickOffThreshold) _stickSuppress = false;
            return;
        }

        // 页面变了（Shell 跳转不会触发 OnStop）：停连发并上锁
        if (_stickRepeatAxis != 0 && !IsSameShellRoute(_stickRepeatRoute))
        {
            StopStickRepeat();
            _stickSuppress = true;
            return;
        }

        // 回滞判定：还没按住时用 0.50 起，已按住时降到 0.38 才算松开
        bool on = _stickRepeatAxis != 0 ? mag > StickOffThreshold : mag > StickOnThreshold;

        int axis = 0, dir = 0;
        Keycode key = Keycode.DpadUp;

        if (on && ax >= ay)                      // 水平主导
        {
            axis = 1;
            dir  = x < 0 ? -1 : +1;
            key  = dir < 0 ? Keycode.DpadLeft : Keycode.DpadRight;
        }
        else if (on)                             // 垂直主导
        {
            axis = 2;
            dir  = y < 0 ? -1 : +1;
            key  = dir < 0 ? Keycode.DpadUp : Keycode.DpadDown;
        }

        if (axis == 0)
        {
            ReleaseStickRepeat();                // 松手：补 Up 并停
            return;
        }

        // 换轴或换向：先松开旧的，再按新方向重新起
        bool turning = _stickRepeatAxis != 0 && (axis != _stickRepeatAxis || dir != _stickRepeatDir);
        if (turning)
            ReleaseStickRepeat();

        if (_stickRepeatAxis == 0)
        {
            GamepadRouter.Dispatch(key, KeyEventActions.Down);
            // 上下所有页面语义一致（都是移动），一律连发；
            // 左右只有"移动光标"类页面连发，设置页/编辑器那种"左右=改值"的页面只单步。
            if (axis == 2 || HorizontalRepeatAllowed())
                // 换向/换轴是明确的连续意图：首延迟直接压到间隔值，不然要等 320ms 才有下一个动作
                StartStickRepeat(axis, dir, key, turning ? StickRepeatIntervalMs : StickRepeatDelayMs);
            else
                ArmStickOnce(axis, dir, key);
        }
    }

    /// <summary>
    /// 按下但不排连发：主要用于左右在"改值"类页面只单步。
    /// 仍要记状态，松开时好补一次 Up 跟 Down 配对。
    /// </summary>
    private void ArmStickOnce(int axis, int dir, Keycode key)
    {
        StopStickRepeat();
        _stickRepeatAxis  = axis;
        _stickRepeatDir   = dir;
        _stickRepeatKey   = key;
        _stickRepeatRoute = CurrentShellRouteName();
    }

    private void StartStickRepeat(int axis, int dir, Keycode key, int firstDelayMs)
    {
        ArmStickOnce(axis, dir, key);
        ScheduleStickRepeat(axis, dir, key, firstDelayMs);
    }

    private void ScheduleStickRepeat(int axis, int dir, Keycode key, int delayMs)
    {
        var runnable = new Java.Lang.Runnable(() =>
        {
            if (_stickRepeatAxis != axis || _stickRepeatDir != dir) return;   // 已松开或换向
            // 推着摇杆跳页（Shell 导航不触发 OnStop）：立刻停并上锁，
            // 别让残留连发打到新页面，也别让还推着的手在新页面又按一下。
            if (!IsSameShellRoute(_stickRepeatRoute))
            {
                StopStickRepeat();
                _stickSuppress = true;
                return;
            }
            GamepadRouter.Dispatch(key, KeyEventActions.Down);
            ScheduleStickRepeat(axis, dir, key, StickRepeatIntervalMs);
        });
        _stickRepeatRunnable = runnable;
        _stickHandler.PostDelayed(runnable, delayMs);
    }

    /// <summary>松开当前连发键：先补一次 Up（与 Down 配对），再清状态与定时器。</summary>
    private void ReleaseStickRepeat()
    {
        if (_stickRepeatAxis != 0)
            GamepadRouter.Dispatch(_stickRepeatKey, KeyEventActions.Up);
        StopStickRepeat();
    }

    private void StopStickRepeat()
    {
        _stickRepeatAxis  = 0;
        _stickRepeatDir   = 0;
        _stickRepeatRoute = null;
        if (_stickRepeatRunnable is not null)
        {
            _stickHandler.RemoveCallbacks(_stickRepeatRunnable);
            _stickRepeatRunnable = null;
        }
    }

    /// <summary>
    /// 左右方向是否允许摇杆连发。默认允许，只拦"左右=改值"的页面：
    /// 1) 页面自己登记的开关（设置页 / 编辑器 OnAppearing 置 false，最可靠）
    /// 2) 路由名兜底，防止页面忘记登记
    /// 上下不经过这里，所有页面照旧连发。
    /// </summary>
    private static bool HorizontalRepeatAllowed()
        => GamepadRouter.HorizontalRepeatPermitted
        && CurrentShellRouteName() is not ("SettingsPage" or "PkmEditorPage");

    /// <summary>
    /// 当前 Shell 路由名（最后一段），如 "MainPage" / "GamePage" / "PkmEditorPage"。
    /// 读路由而不是页面实例：首页用 ContentTemplate 延迟创建，
    /// 走 NavigationStack / CurrentPage 取不到稳定实例，会把首页误判成单步。
    /// </summary>
    private static string? CurrentShellRouteName()
    {
        var loc = Microsoft.Maui.Controls.Shell.Current?.CurrentState?.Location?.OriginalString;
        if (string.IsNullOrEmpty(loc)) return null;
        int q = loc.IndexOf('?');
        if (q >= 0) loc = loc[..q];
        int slash = loc.LastIndexOf('/');
        return slash >= 0 ? loc[(slash + 1)..] : loc;
    }

    /// <summary>路由是否仍停在起连发时的那一页。</summary>
    private static bool IsSameShellRoute(string? route)
        => string.Equals(CurrentShellRouteName(), route, StringComparison.Ordinal);

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == RequestPickDirectory)
            DirectoryPickResult?.Invoke(resultCode == Result.Ok ? data?.Data : null);
        else if (requestCode == RequestPickFile)
            FilePickResult?.Invoke(resultCode == Result.Ok ? data?.Data : null);
    }
}
