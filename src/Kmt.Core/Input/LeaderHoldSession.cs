namespace Kmt.Core.Input;

/// <summary>延迟窗口的结束方式。</summary>
public enum LeaderHoldEnd
{
    /// <summary>没结束。</summary>
    None,

    /// <summary>宏命中了：窗口里吞下的按键**全部丢弃**（这正是"抢占成功"）。</summary>
    Matched,

    /// <summary>没命中：把扣住的按键还给系统（回放），此后不再拦截。</summary>
    Replayed,
}

/// <summary>
/// 回放计划：**先补齐缺的按下，再补上已松开的释放**。
///
/// 顺序不能反：系统必须"同时看到"完整的组合（例如 win+shift+copilot）才会执行 Copilot 原生快捷键，
/// 先把已经松开的键补上 up 的话，那个组合在系统眼里从来没有同时成立过。
/// </summary>
public sealed record LeaderReplayPlan(IReadOnlyList<int> MissingDowns, IReadOnlyList<int> ReleasedUps)
{
    public bool IsEmpty => MissingDowns.Count == 0 && ReleasedUps.Count == 0;
}

/// <summary>
/// **leader 延迟窗口**：具体键（Copilot/F23 这类非普通修饰键）按下时先扣住不发，看后续是走宏还是还给系统。
///
/// 使用者的规则（本类就是这条规则的实现）：
///  · 按下具体键 → 扣住，**窗口内所有按键都扣住**；
///  · 期间按出对应的宏组合 → 全部吞掉并执行宏（<see cref="LeaderHoldEnd.Matched"/>）；
///  · 期间按下的键在宏列表里已经没有匹配了 → **立刻回放**（扣住的按键还给系统）；
///  · 全部松开 → 回放（所以"按一下 Copilot 再松开"仍然弹出 Copilot 原生功能）；
///  · **连续 5 秒没有新的按键事件** → 回放（时限按"最后一次事件"算，不是按下那一刻算）。
///
/// 时限为什么按"最后一次事件"算：顺序触发可以很长（例如 copilot + 10 个键）。
/// 从 leader 按下算起的话，敲到第 6 个键时窗口就过期了，整段宏再也触发不了 ——
/// 那是"能用"与"不能用"的区别，不是调参问题。
///
/// 为什么只扣"具体键"、不扣 Ctrl/Shift/Alt/Win：回放只能靠 SendInput 注入，而注入在管理员窗口
/// （UIPI）与部分游戏里会被丢掉 —— 那些键是打字语义的一部分（Shift 打大写），扣了它们就等于
/// 让每一次大写字母都走"扣下 → 注入"，一旦注入被丢，**那一下按键就真的没了**。
/// Copilot/F23 不参与打字语义，扣它没有这个风险。
///
/// 线程约定：只在钩子线程内使用（与 <see cref="Triggers.TriggerEngine"/> 相同）。
/// 时限检查写在事件路径上而不是定时器上：没有按键事件时窗口什么也没扣住，不需要定时器；
/// 而这样也不会出现"定时器与钩子线程同时改状态"的竞态。
/// </summary>
public sealed class LeaderHoldSession
{
    /// <summary>默认时限：按住 leader 后这么久没有后续，就把扣住的按键还给系统。</summary>
    public const int DefaultTimeoutMs = 5_000;

    /// <summary>参与本次延迟的键，按首次按下的顺序。</summary>
    private readonly List<int> _order = new(8);

    /// <summary>系统当前认为按下的键（放行过的 down、以及我们注入的 down）。</summary>
    private readonly HashSet<int> _osDown = new();

    /// <summary>物理上仍被按住的键（我们看到的 down 减去 up）——用于判断"全部松开"与哪些键要补 up。</summary>
    private readonly HashSet<int> _physicalDown = new();

    private long _startedAtMs;
    private long _lastEventMs;
    private int _timeoutMs = DefaultTimeoutMs;

    public bool IsActive { get; private set; }

    public long StartedAtMs => _startedAtMs;

    public int TimeoutMs => _timeoutMs;

    /// <summary>参与本次延迟的键（供日志/诊断）。</summary>
    public IReadOnlyList<int> Keys => _order;

    /// <summary>
    /// 打开窗口。<paramref name="chordKeys"/> 是此刻**已经按下**的键（它们此前已放行给系统，
    /// 例如 Copilot 键一起报上来的 win/shift —— 它们的按下事件收不回来了），
    /// <paramref name="distinctiveKey"/> 是触发窗口的那个具体键（它的按下被我们吞掉了）。
    /// </summary>
    public void Begin(long nowMs, IReadOnlyList<int> chordKeys, int distinctiveKey, int timeoutMs = DefaultTimeoutMs)
    {
        _order.Clear();
        _osDown.Clear();
        _physicalDown.Clear();

        foreach (int key in chordKeys)
        {
            if (!_order.Contains(key)) _order.Add(key);
            _osDown.Add(key);          // 之前放行过 → 系统知道它按着
            _physicalDown.Add(key);
        }

        if (!_order.Contains(distinctiveKey)) _order.Add(distinctiveKey);
        _osDown.Remove(distinctiveKey);   // 它的按下被吞了 → 系统还不知道
        _physicalDown.Add(distinctiveKey);

        _startedAtMs = nowMs;
        _lastEventMs = nowMs;
        _timeoutMs = timeoutMs > 0 ? timeoutMs : DefaultTimeoutMs;
        IsActive = true;
    }

    /// <summary>
    /// 处理窗口内的一个按键事件。返回值 = 是否吞掉。
    /// </summary>
    /// <param name="continuesSequence">
    /// 这个键还能不能继续某个候选序列（由 <see cref="Triggers.TriggerEngine"/> 的 leader 判定给出）。
    /// false 就表示"宏列表里已经没有匹配了"，窗口立刻结束并回放。
    /// </param>
    public bool OnKey(int virtualKey, bool isDown, bool continuesSequence, long nowMs,
        out LeaderHoldEnd end, out LeaderReplayPlan? plan)
    {
        end = LeaderHoldEnd.None;
        plan = null;

        if (!IsActive) return false;

        // 空闲超时：从"最后一次按键事件"算起（长序列可以慢慢敲，见类注释）。
        if (nowMs - _lastEventMs > _timeoutMs)
        {
            end = LeaderHoldEnd.Replayed;
            plan = BuildPlan();
            IsActive = false;
            return false;
        }

        _lastEventMs = nowMs;

        if (isDown)
        {
            if (!continuesSequence)
            {
                // 没有匹配了：扣住的按键还给系统，这个键正常放行。
                end = LeaderHoldEnd.Replayed;
                plan = BuildPlan();
                IsActive = false;
                return false;
            }

            if (!_order.Contains(virtualKey)) _order.Add(virtualKey);

            // 只有"我们吞掉了它的按下"才等于"系统不知道它按着"。
            // 已经在按着的（自动重复、或此前放行过）不能记成"系统不知道"，否则回放会重复补一个按下。
            if (!_physicalDown.Contains(virtualKey)) _osDown.Remove(virtualKey);
            _physicalDown.Add(virtualKey);
            return true;
        }

        // 释放事件：物理状态要更新，但**系统状态不动** —— 这个 up 被我们吞了，
        // 系统那边还停在"按下"（放行过 down 的键尤其如此），它的 up 由回放计划补上。
        _physicalDown.Remove(virtualKey);

        if (_physicalDown.Count == 0)
        {
            // 全部松开：回放（"按一下 Copilot 再松开"就走这条路）。
            end = LeaderHoldEnd.Replayed;
            plan = BuildPlan();
            IsActive = false;
        }

        return true;
    }

    /// <summary>宏命中：窗口里扣下的按键全部丢弃（不还给系统）。</summary>
    public void EndMatched() => IsActive = false;

    /// <summary>强制结束（配置重载、钩子重装、引擎停止）。不产生回放。</summary>
    public void Cancel() => IsActive = false;

    /// <summary>
    /// 两趟回放计划：先补缺的 down（让系统此刻看到完整组合），再补已松开的 up。
    /// </summary>
    private LeaderReplayPlan BuildPlan()
    {
        var downs = new List<int>(_order.Count);
        var ups = new List<int>(_order.Count);

        foreach (int key in _order)
        {
            if (!_osDown.Contains(key)) downs.Add(key);
            if (!_physicalDown.Contains(key)) ups.Add(key);
        }

        return new LeaderReplayPlan(downs, ups);
    }
}
