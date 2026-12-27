namespace PKHeX.Mobile.Services;

/// <summary>
/// 系统返回（返回键 / 手势 + 预测性返回）的统一入口。
///
/// 目标：让「滑动返回」与手柄 B 键走完全同一套逻辑 —— 先关浮层/菜单，
/// 有未保存改动就先问，最后才真的返回上一页。
///
/// 各页面在 OnAppearing 里 <see cref="Bind"/> 自己的返回动作（返回 true 表示已消费），
/// 在 OnDisappearing 里 <see cref="Unbind"/>。没有页面注册时，MainActivity 里的
/// 全局返回回调兜底执行「返回上一页」。
/// </summary>
public static class BackCoordinator
{
    private static Func<bool>? _handler;

    public static void Bind(Func<bool> handler) => _handler = handler;

    /// <summary>只在本页仍是当前注册者时解绑，避免页面切换时误清掉新页面的处理器。</summary>
    public static void Unbind(Func<bool>? handler = null)
    {
        if (handler is null || _handler == handler)
            _handler = null;
    }

    /// <returns>true = 已被当前页面消费，调用方不要再 pop。</returns>
    public static bool TryHandle()
    {
        // ① 最上层模态：上屏自绘浮层（确认 / 输入 / 多行选择）。
        //    手柄键走 GamepadRouter.ModalInterceptor，但返回手势 / 系统返回不走 KeyEvent，
        //    不在这里先关掉的话会被当成「关详情 / 返回上一页」，浮层反而留在屏幕上。
        if (Controls.ThDialog.CloseCurrent()) return true;

        // ② 次上层：真双屏的下屏浮层（放生确认 / Start 菜单 / 管理银行 / 切换存档 / 我接收的礼物）。
        //    返回只关浮层，浮层自己的 OnDismiss 会把下屏还原成它下面的详情或格子。
        if (BottomScreenState.Kind == BottomKind.Sheet)
        {
            BottomScreenState.DismissSheet();
            return true;
        }

        try { return _handler?.Invoke() ?? false; }
        catch { return false; }
    }
}
