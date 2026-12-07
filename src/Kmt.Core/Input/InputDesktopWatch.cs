namespace Kmt.Core.Input;

/// <summary>输入桌面状态的迁移结果。</summary>
public enum InputDesktopAction
{
    /// <summary>没有变化。</summary>
    None,

    /// <summary>刚刚发现输入不再落在我们的桌面上（锁屏 / UAC 安全桌面 / 会话切换）。</summary>
    MarkedAway,

    /// <summary>输入桌面回来了，而且离开得够久 —— 调用方应当**主动重装钩子**并清空输入状态。</summary>
    ReturnedReinstall,
}

/// <summary>
/// "输入桌面在不在这边"的状态机（纯策略，可单测）。
///
/// 为什么需要它：Windows 在锁屏 / UAC 安全桌面 / 会话切换期间**不会**把输入送给普通桌面的低级钩子，
/// 也不会把这段时间的"钩子静默"当成异常。实测（2026-09-22 16:08，真机日志）用户回来后敲的三个键
/// 只有 Raw 看见，看门狗据此重装 —— 而真相是那 48.7 秒里输入根本没走在我们的桌面上。
///
/// 处理办法不是"猜"，而是**按输入桌面本身判断**：
///   · 不在我们的桌面 → 停用存活判定（<see cref="ChannelLiveness.LivenessVerdict.SessionNotOurs"/>）；
///   · 回来时如果离开得够久（<see cref="MinimumAwayMs"/>），**主动重装一次钩子**——
///     因为 Windows 完全可能在这段时间里把钩子摘掉，而我们在那期间无法观察（09-22 那次失明 48.7 秒）。
///
/// 为什么要有"离开得够久"的门槛：切换桌面时探测可能抖动一两下，抖动不该触发重装。
/// </summary>
public static class InputDesktopWatch
{
    /// <summary>离开多久才算"真的离开过"（毫秒）。短于它的抖动只记录、不重装。</summary>
    public const int MinimumAwayMs = 1000;

    /// <summary>
    /// 观察一次输入桌面状态。
    /// </summary>
    /// <param name="isOurs">当前输入是否落在本进程所在的桌面。</param>
    /// <param name="nowMs">当前单调时刻（毫秒）。</param>
    /// <param name="awaySinceMs">
    /// 状态：上一次开始"不在我们这边"的时刻；-1 表示一直在我们这边。调用方持有它。
    /// </param>
    /// <param name="minimumAwayMs">离开多久才算真的离开过。</param>
    public static InputDesktopAction Observe(bool isOurs, long nowMs, ref long awaySinceMs, int minimumAwayMs = MinimumAwayMs)
    {
        if (isOurs)
        {
            if (awaySinceMs < 0) return InputDesktopAction.None;

            long away = nowMs - awaySinceMs;
            awaySinceMs = -1;
            return away >= minimumAwayMs ? InputDesktopAction.ReturnedReinstall : InputDesktopAction.None;
        }

        if (awaySinceMs < 0)
        {
            awaySinceMs = nowMs;
            return InputDesktopAction.MarkedAway;
        }

        return InputDesktopAction.None;
    }
}
