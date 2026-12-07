namespace Kmt.Infrastructure.Input;

/// <summary>
/// 按键事件回调：(虚拟键码, 是否按下, 分段时刻) → 是否要求吞掉该键。
/// <paramref name="segments"/> 用 <c>ref</c> 传，是为了让引擎在**同一帧**里填判定/入队/回放的时刻，
/// 而不需要任何额外缓冲或分配。
/// </summary>
public delegate bool KeyEventCallback(int virtualKey, bool isDown, ref CallbackSegments segments);

/// <summary>
/// 一次钩子回调的分段时刻（原始单调计数，只用于算差值）。
///
/// 为什么要有它（0.2.0 的 A2）：0.1.5 只记录"整段回调耗时"，于是真机上那个 426 255 微秒
/// （426 ms）的回调至今只能靠猜是哪一段慢 —— 而"慢"可能来自四处完全不同的地方：
/// 键码解码、触发判定、动作入队、leader 回放注入（后者会做一次内核往返）。
///
/// 这些时刻由输入层（Entry / Mapped）与引擎（Judged / Enqueued / Replay）分别填写，
/// 字段为 0 表示那一段没有发生（例如这次回调不是回放）。整个结构是普通 struct，
/// 通过 <c>ref</c> 参数传递、随事件按值携带，**不产生任何分配**。
/// </summary>
public struct CallbackSegments
{
    /// <summary>
    /// 本次回调的单调时刻（毫秒），由输入层取一次往下传（L5）。
    /// 0.1.5 在回调里各自取时 2–3 次，同一个事件算出不同的"现在"。
    /// </summary>
    public long NowMs;

    /// <summary>回调入口。</summary>
    public long Entry;

    /// <summary>键码解码 + 映射完成。</summary>
    public long Mapped;

    /// <summary>触发判定完成（由引擎填）。</summary>
    public long Judged;

    /// <summary>动作入队完成（由引擎填；这次没有入队则为 0）。</summary>
    public long Enqueued;

    /// <summary>leader 回放注入完成（由引擎填；这次没有回放则为 0）。</summary>
    public long Replay;

    public readonly bool HasJudged => Judged != 0;

    public readonly bool HasEnqueued => Enqueued != 0;

    public readonly bool HasReplay => Replay != 0;
}

/// <summary>
/// 一次"慢回调"的现场快照：整段耗时、阈值、分段时刻，以及当时的 GC 次数。
///
/// 为什么带 GC 次数：0.1.5 期间观察到 gen0 回收极罕见（2.7 小时 1 次），所以一旦慢回调与
/// 某次回收同时发生，光看耗时无法区分"我们的代码慢"与"GC 停了一下"。两者必须一起落盘。
/// </summary>
/// <param name="Micros">整段回调耗时（微秒）。</param>
/// <param name="ThresholdMicros">判定阈值（微秒）。</param>
/// <param name="Segments">分段时刻。</param>
/// <param name="Gen0Collections">当时累计 Gen0 回收次数。</param>
/// <param name="Gen1Collections">当时累计 Gen1 回收次数。</param>
/// <param name="Gen2Collections">当时累计 Gen2 回收次数。</param>
public readonly record struct SlowCallbackInfo(
    double Micros,
    int ThresholdMicros,
    CallbackSegments Segments,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections);
