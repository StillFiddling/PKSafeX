using System.Windows.Input;

namespace PKHeX.Mobile.Controls;

/// <summary>
/// 卡片触摸手势（Android）：短按触发 TapCommand，按住约 350ms 触发 Command（长按），移动超过容差取消本次手势。
/// 不用 MAUI 的 PointerGestureRecognizer（Android 触屏不派发 PointerPressed），也不和 TapGestureRecognizer
/// 叠加在同一个视图上（两套 touch 监听会互相覆盖）；这里用一套原生 Touch 同时处理轻点与长按。
/// DOWN 由本视图消费以拿到完整的 MOVE/UP/CANCEL；外层 ScrollView/RecyclerView 仍会在滑动时正常拦截滚动。
/// </summary>
public static class LongPress
{
    public static readonly BindableProperty CommandProperty = BindableProperty.CreateAttached(
        "Command", typeof(ICommand), typeof(LongPress), null, propertyChanged: OnPropertyChanged);

    public static readonly BindableProperty TapCommandProperty = BindableProperty.CreateAttached(
        "TapCommand", typeof(ICommand), typeof(LongPress), null, propertyChanged: OnPropertyChanged);

    public static ICommand? GetCommand(BindableObject view)
        => (ICommand?)view.GetValue(CommandProperty);

    public static void SetCommand(BindableObject view, ICommand? value)
        => view.SetValue(CommandProperty, value);

    public static ICommand? GetTapCommand(BindableObject view)
        => (ICommand?)view.GetValue(TapCommandProperty);

    public static void SetTapCommand(BindableObject view, ICommand? value)
        => view.SetValue(TapCommandProperty, value);

    private static void OnPropertyChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is not View view)
            return;

        var hold = GetCommand(view);
        var tap = GetTapCommand(view);
        var handler = view.Behaviors.OfType<LongPressBehavior>().FirstOrDefault();

        if (hold is null && tap is null)
        {
            if (handler is not null)
            {
                handler.Command = null;
                handler.TapCommand = null;
                view.Behaviors.Remove(handler);
            }
            return;
        }

        if (handler is null)
        {
            handler = new LongPressBehavior();
            view.Behaviors.Add(handler);
        }
        handler.Command = hold;
        handler.TapCommand = tap;
    }
}

internal sealed class LongPressBehavior : Behavior<View>
{
    private const int HoldMs = 350;

    public ICommand? Command { get; set; }
    public ICommand? TapCommand { get; set; }

    private View? _view;

    protected override void OnAttachedTo(View bindable)
    {
        base.OnAttachedTo(bindable);
        _view = bindable;
        bindable.HandlerChanged += OnHandlerChanged;
#if ANDROID
        Hook();
#endif
    }

    protected override void OnDetachingFrom(View bindable)
    {
        bindable.HandlerChanged -= OnHandlerChanged;
#if ANDROID
        Unhook();
        Cancel();
#endif
        _view = null;
        base.OnDetachingFrom(bindable);
    }

#if ANDROID
    private Android.Views.View? _platform;
    private IDispatcherTimer? _timer;
    private bool _pressed;
    private bool _fired;
    private bool _moved;
    private float _startX;
    private float _startY;
    private float _slop;

    private void OnHandlerChanged(object? sender, EventArgs e) => Hook();

    private void Hook()
    {
        if (_view?.Handler?.PlatformView is not Android.Views.View pv)
            return;
        if (ReferenceEquals(pv, _platform))
            return;

        Unhook();
        _platform = pv;
        var density = pv.Context?.Resources?.DisplayMetrics?.Density ?? 1f;
        _slop = 12f * density; // 12dp 容差，手指轻微抖动不算滑动
        pv.Touch += OnTouch;
    }

    private void Unhook()
    {
        if (_platform is null)
            return;
        _platform.Touch -= OnTouch;
        _platform = null;
    }

    private void OnTouch(object? sender, Android.Views.View.TouchEventArgs e)
    {
        var ev = e.Event;
        if (ev is null)
            return;

        switch (ev.ActionMasked)
        {
            case Android.Views.MotionEventActions.Down:
                // 消费 DOWN 才能稳定拿到后续 MOVE/UP/CANCEL；滑动时外层滚动容器会拦截并给本视图发 CANCEL
                e.Handled = true;
                _pressed = true;
                _fired = false;
                _moved = false;
                _startX = ev.GetX();
                _startY = ev.GetY();
                CancelTimer();
                var timer = _view?.Dispatcher.CreateTimer();
                if (timer is null)
                    return;
                timer.Interval = TimeSpan.FromMilliseconds(HoldMs);
                timer.IsRepeating = false;
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    if (!_pressed || _fired || _moved)
                        return;
                    _fired = true;
                    var cmd = Command;
                    if (cmd is not null && cmd.CanExecute(null))
                        cmd.Execute(null);
                };
                _timer = timer;
                timer.Start();
                break;

            case Android.Views.MotionEventActions.Move:
                if (!_pressed)
                    return;
                e.Handled = true;
                if (_fired)
                    return;
                var dx = ev.GetX() - _startX;
                var dy = ev.GetY() - _startY;
                if ((dx * dx) + (dy * dy) > _slop * _slop)
                {
                    // 滑动了：长按和轻点都取消
                    _pressed = false;
                    _moved = true;
                    CancelTimer();
                }
                break;

            case Android.Views.MotionEventActions.Up:
            case Android.Views.MotionEventActions.Cancel:
            {
                e.Handled = true;
                bool fired = _fired;
                bool pressed = _pressed;
                bool moved = _moved;
                _pressed = false;
                _fired = false;
                CancelTimer();
                if (ev.ActionMasked == Android.Views.MotionEventActions.Up && !fired && pressed && !moved)
                {
                    var tap = TapCommand;
                    if (tap is not null && tap.CanExecute(null))
                        tap.Execute(null);
                }
                break;
            }
        }
    }

    private void CancelTimer()
    {
        if (_timer is null)
            return;
        _timer.Stop();
        _timer = null;
    }

    private void Cancel()
    {
        _pressed = false;
        _fired = false;
        _moved = false;
        CancelTimer();
    }
#endif
}