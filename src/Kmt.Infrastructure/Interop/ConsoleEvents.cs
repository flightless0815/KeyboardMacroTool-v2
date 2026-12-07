namespace Kmt.Infrastructure.Interop;

/// <summary>
/// 控制台事件（0.2.0 S8）。
///
/// 为什么必须有它：关掉控制台窗口既不会触发 <c>Console.CancelKeyPress</c>，也不会给
/// <c>ProcessExit</c> 足够预算 —— 只有 <c>SetConsoleCtrlHandler</c> 能拿到 CTRL_CLOSE_EVENT。
/// 0.1.5 没挂它，于是"关窗口"这种结束方式永远走不到 Stop()，那一场就变成"未正常结束"
/// （实测 150 场里 76 场）。
///
/// <see cref="NativeMethods"/> 是 internal，所以这里给引擎侧一个公开的薄壳；
/// 回调一律返回 false（交回默认处理），绝不阻止系统继续关闭进程。
/// </summary>
public static class ConsoleEvents
{
    /// <summary>必须存活到进程结束，否则委托被回收后回调就成野指针。</summary>
    private static NativeMethods.ConsoleCtrlHandlerRoutine? _handler;

    /// <summary>
    /// 注册"控制台要关闭/注销/关机"的回调。
    /// </summary>
    /// <param name="onEvent">接收人类可读原因；必须**很快**返回（预算只有秒级）。</param>
    /// <returns>挂上了返回 true；没有控制台可挂时返回 false（托盘模式双击启动就是这样）。</returns>
    public static bool Register(Action<string> onEvent)
    {
        if (onEvent is null) return false;

        _handler = type =>
        {
            try
            {
                onEvent(Describe(type));
            }
            catch
            {
                // 兜底路径里再抛就没人接了
            }

            return false;
        };

        try
        {
            return NativeMethods.SetConsoleCtrlHandler(_handler, add: true);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>控制台事件类型 → 人类可读原因（会写进会话记录的 endedBy）。</summary>
    public static string Describe(uint ctrlType) => ctrlType switch
    {
        NativeMethods.CtrlCEvent => "控制台中断",
        NativeMethods.CtrlBreakEvent => "控制台中断",
        NativeMethods.CtrlCloseEvent => "控制台窗口被关闭",
        NativeMethods.CtrlLogoffEvent => "系统注销",
        NativeMethods.CtrlShutdownEvent => "系统关机",
        _ => "控制台事件",
    };
}
