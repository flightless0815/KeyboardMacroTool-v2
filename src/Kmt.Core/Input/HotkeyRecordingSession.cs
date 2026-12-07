using Kmt.Core.Keys;
using Kmt.Core.Triggers;

namespace Kmt.Core.Input;

/// <summary>一段录制的结束原因。</summary>
public enum HotkeyRecordingEnd
{
    /// <summary>正常录到一段可用的热键（"全部松开"时结束）。</summary>
    Completed,

    /// <summary>用户按了 Esc：取消，不产生结果。</summary>
    Cancelled,

    /// <summary>超时（一直没人按键，或整段拖得太久）：不产生结果，屏蔽随之解除。</summary>
    TimedOut,

    /// <summary>只按了修饰键就全部松开 —— 那不是一段可用的热键。</summary>
    ModifiersOnly,
}

/// <summary>
/// 「录制热键」的状态机：**在引擎的键盘钩子上**记录一段真实的按键。
///
/// 为什么必须放在钩子层（实测缺陷）：界面用 WinForms 的 KeyDown/KeyUp 录制时，
///  1. Win 组合根本不进窗口（归 shell 处理）—— 录制时按 Win+S 直接弹出搜索、Win+L 直接锁屏；
///  2. Copilot 键在窗口层看不到（它被 shell 当成 win+shift+F23 拦掉），所以"识别不到 copilot 键"；
///  3. 第一个非修饰键按下就结束，多键序列（win+Lshift+copilot+m+c）永远录不出来。
///
/// 本状态机遵守使用者定义的规则：
///  · **开始**：按下第一个键（通常是修饰键）就开始记；
///  · **过程**：按按下顺序记下每个不同的键，重复键只记一次（热键文本本身就是去重的）；
///  · **结束**：**全部松开**时结束；只按了修饰键不算热键；
///  · **录制期间吞掉所有按键** —— 不吞的话 win+shift+F23 会在录制时弹出 Copilot，
///    而"吞"这件事只有在钩子层做得到。Esc 取消，且 Esc 不会被记进热键。
///
/// 线程约定：只在钩子线程内使用（与 <see cref="TriggerEngine"/> 相同的约定）；<see cref="Text"/>
/// 会分配字符串，只允许在非热路径（录制结束后的上报）调用。
/// </summary>
public sealed class HotkeyRecordingSession
{
    /// <summary>整段录制的硬上限：防止界面崩了以后键盘一直被吃掉。</summary>
    public const int DefaultTotalTimeoutMs = 60_000;

    /// <summary>一个键都没按的空等上限（界面开着录制、人去干别的了）。</summary>
    public const int DefaultIdleTimeoutMs = 15_000;

    /// <summary>最多记这么多步（够"10 个额外按键 + 重复 + 修饰键"，也防止异常事件流把内存撑大）。</summary>
    public const int MaxKeys = 32;

    /// <summary>Esc：取消录制（它本身绝不能成为热键的一部分）。</summary>
    private const int VkEscape = 0x1B;

    private readonly List<int> _order = new(MaxKeys);
    private readonly PressedKeys _pressed = new();
    private int _totalTimeoutMs = DefaultTotalTimeoutMs;
    private int _idleTimeoutMs = DefaultIdleTimeoutMs;
    private long _startedAtMs;
    private long _lastKeyMs;

    public bool IsActive { get; private set; }

    public long StartedAtMs => _startedAtMs;

    /// <summary>按下顺序记下的键（**保留重复**：顺序触发里同一个键按两次就是两步）。结束后仍可读。</summary>
    public IReadOnlyList<int> Keys => _order;

    /// <summary>录制结果的规范热键文本（会分配，只在上报时调用）。</summary>
    public string Text => HotkeyText.Compose(_order);

    public void Start(long nowMs, int totalTimeoutMs = DefaultTotalTimeoutMs, int idleTimeoutMs = DefaultIdleTimeoutMs)
    {
        _order.Clear();
        _pressed.Clear();
        _totalTimeoutMs = totalTimeoutMs > 0 ? totalTimeoutMs : DefaultTotalTimeoutMs;
        _idleTimeoutMs = idleTimeoutMs > 0 ? idleTimeoutMs : DefaultIdleTimeoutMs;
        _startedAtMs = nowMs;
        _lastKeyMs = nowMs;
        IsActive = true;
    }

    /// <summary>
    /// 处理一个按键事件。返回值表示**是否吞掉这个键**：录制期间一律吞（这正是让 Win 组合与 Copilot 键
    /// 在录制时不触发系统动作的前提）。
    /// </summary>
    /// <param name="ended">非 null 表示这段录制到此结束。</param>
    /// <param name="keys">结束时按下顺序的快照（仅 Completed 时有意义；在钩子线程上只做一次数组拷贝）。</param>
    public bool OnKey(int virtualKey, bool isDown, long nowMs, out HotkeyRecordingEnd? ended, out int[]? keys)
    {
        ended = null;
        keys = null;

        if (!IsActive) return false;

        _lastKeyMs = nowMs;

        if (isDown)
        {
            // Esc 取消：它本身绝不能成为热键的一部分（否则用户没法取消一个录错的组合）。
            if (virtualKey == VkEscape)
            {
                Stop();
                ended = HotkeyRecordingEnd.Cancelled;
                return true;
            }

            _pressed.Add(virtualKey);

            // **重复键如实记下来**：顺序触发里 copilot+p+n+p 的两次 p 是两个不同的步骤，
            // 去重之后就永远触发不了了。全按触发不需要在这里操心 —— 它在解析时就把重复折叠成一组键。
            if (_order.Count < MaxKeys) _order.Add(virtualKey);
            return true;
        }

        _pressed.Remove(virtualKey);

        // 还没松完，或什么都还没按到：继续录。
        if (_pressed.Count > 0 || _order.Count == 0) return true;

        ended = HotkeyText.IsModifiersOnly(_order) ? HotkeyRecordingEnd.ModifiersOnly : HotkeyRecordingEnd.Completed;
        keys = _order.ToArray();
        Stop();
        return true;
    }

    /// <summary>
    /// 超时检查（由引擎的周期线程调用，不在钩子线程上）。
    /// 没有这个，界面一旦崩掉/断开，键盘就会被一段永远不结束的录制一直吃掉。
    /// </summary>
    public HotkeyRecordingEnd? Tick(long nowMs)
    {
        if (!IsActive) return null;

        bool tooLong = nowMs - _startedAtMs > _totalTimeoutMs;
        bool idle = _order.Count == 0 && nowMs - Math.Max(_lastKeyMs, _startedAtMs) > _idleTimeoutMs;

        if (!tooLong && !idle) return null;

        Stop();
        return HotkeyRecordingEnd.TimedOut;
    }

    /// <summary>结束录制（取消 / 超时 / 界面主动停）。<see cref="Keys"/> 保留最后一次的记录供显示。</summary>
    public void Stop()
    {
        IsActive = false;
        _pressed.Clear();
    }
}
