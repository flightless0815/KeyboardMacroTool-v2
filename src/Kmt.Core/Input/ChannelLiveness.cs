namespace Kmt.Core.Input;

/// <summary>
/// 输入通道存活判定的**纯策略**：把"该不该重装钩子"从 Win32 细节里剥出来，使它可以被逐条覆盖的
/// 单元测试（含真实误判场景）验证 —— 这是它放在 <c>Kmt.Core</c> 而不是 <c>Kmt.Infrastructure</c>
/// 的唯一理由：<c>InputHost</c> 只负责采集证据并执行决定，判定本身完全由本类给出。
///
/// 背景（见 <c>docs/M1-ACCEPTANCE.md</c>「看门狗误判与修复」）：
/// 引擎同时观察两条通道 —— 低级键盘钩子（真正干活的通道）与 Raw Input（只用来探活）。
/// 旧规则是"最后一次 Raw 比最后一次钩子事件新了一个阈值"，但它有一个必然误判的场景：
/// **长时间空闲后的第一次按键**。同一次击键里 WM_INPUT 可能先于钩子回调被处理，
/// 于是那一刻"钩子看起来静默了 68 秒"，而实际上钩子好好的，只是那 68 秒里根本没人按键。
/// 实测因此连续误重装了 6 次（静默 15554/68695/26176/8626/48004/24468 ms）。
///
/// **2026-09-23 真机复盘的第二次加固**（6 天 5 次触发，日志证据见 <c>docs/ROADMAP.md</c> 第十一节）：
/// 那 5 次的形状完全一致 —— 一段安静期之后回到电脑前敲头几个键，Raw 全看见、钩子一个没看见，
/// 而其中两次明确发生在**锁屏**（前台是 <c>LockApp</c>）与**桌面切换**期间。于是补了两条判据：
///   · <see cref="LivenessVerdict.SessionNotOurs"/>：输入桌面不是我们的（锁屏 / UAC 安全桌面 /
///     会话切换）时，**任何输入都不会送给普通桌面的低级钩子**，那时"钩子没看见"根本不能作为证据；
///   · <see cref="LivenessVerdict.RawAheadTooBrief"/>：分歧必须**持续**一段时间（见
///     <see cref="MinimumDivergenceSpanMs"/>），一次突发不算 —— 回到电脑前的第一串按键正是这个形状。
/// </summary>
public static class ChannelLiveness
{
    /// <summary>
    /// 判定"钩子已失效"所需的最少 Raw Input 事件数。
    ///
    /// 计数的口径很关键：这些事件必须是**钩子静默已经超过阈值之后**才到达的（口径由调用方保证）。
    /// 若按"自钩子最后一次事件以来"计数，钩子静默的头 5 秒里到达的事件会先把计数充到 3，
    /// 之后任何一次按键都会把它顶过阈值 —— 2026-09-15 16:12–16:17 的连环误判正是这样发生的。
    ///
    /// 为什么是 3 而不是 1 或 2：一次按键会产生 down/up 两个事件，2 个事件仍然可能由
    /// "Raw 抢在钩子回调之前"造成；连续 3 个事件还没等到任何钩子回调，才说明钩子真没在收事件。
    /// </summary>
    public const int MinimumRawEventsSinceHook = 3;

    /// <summary>
    /// 分歧（Raw 在流动、钩子静默）必须持续的时长下限（毫秒），否则不判定。
    ///
    /// 为什么需要它：真机上 5 次触发的形状都是"一段安静期之后的头几个按键"——
    /// 3 个事件在 200–500 ms 内到达，看门狗在第 3 个事件上就判定了。而"钩子真死了"的场景里，
    /// 用户会继续打字，分歧自然持续下去。所以要求"从第一个计数事件到现在"至少这么久：
    /// 一次突发不构成证据，持续的分歧才是。代价是重装最多晚这么久 —— 相比误重装（清空输入状态、
    /// 托盘弹"钩子被摘除"、日志噪声）划算得多。
    /// </summary>
    public const int MinimumDivergenceSpanMs = 1500;

    /// <summary>
    /// Raw Input 事件是否**可能**产生一次低级钩子回调。
    ///
    /// 为什么必须过滤：Raw Input 报的是设备原始报文，其中一部分**根本不会**变成键盘事件
    /// （虚拟键码为 0x00/0xFF，例如虚拟键盘/远控驱动发来的无映射报文）。这类事件钩子永远看不到，
    /// 若把它们当作"输入在流动"的证据，看门狗就会在用户停手 5 秒后判定"钩子死了"。
    /// 实测（2026-09-15 16:22，单引擎 90 秒）：Raw 4812 个事件 vs 钩子 2406 个，差的 2406 个**全是**
    /// `vk=0xFF scan=0x2A` 这种无映射报文；它们以约 27/秒的频率持续到来，正是连环误判的来源。
    /// </summary>
    public static bool CanReachHook(int virtualKey) => virtualKey != 0 && virtualKey != 0xFF;

    public enum LivenessVerdict
    {
        /// <summary>证据不足或无需判定：Raw 通道自己也静默，或 Raw 还没领先到一个阈值。</summary>
        NoSignal,

        /// <summary>
        /// 输入桌面不是我们的（锁屏 / UAC 安全桌面 / 会话切换中）：这段输入本来就不会送给普通桌面的
        /// 低级钩子，**不能**据此判定钩子失效。调用方应当在输入桌面回来时主动重装一次并校验
        /// （见 <see cref="InputDesktopWatch"/>）。
        /// </summary>
        SessionNotOurs,

        /// <summary>
        /// Raw 通道明显领先，但自钩子最后一次事件以来 Raw 事件太少 —— 这正是"空闲后第一次按键"
        /// 的形态，属于需要抑制的误判风险时刻，**不能**据此重装。
        /// </summary>
        RawAheadButThin,

        /// <summary>
        /// 事件数够了，但分歧持续得太短（一次突发）：同样不判定。真死的钩子会在用户继续打字时
        /// 自然越过 <see cref="MinimumDivergenceSpanMs"/>。
        /// </summary>
        RawAheadTooBrief,

        /// <summary>钩子确实没在收事件（Raw 持续活动、事件数够、且分歧已持续一段时间），应当立即重装。</summary>
        HookDead,
    }

    /// <param name="Verdict">判定结果。</param>
    /// <param name="HookAgeMs">钩子距最后一次事件（或安装）的时长，用于日志。</param>
    /// <param name="RawAgeMs">Raw Input 距最后一次事件的时长。</param>
    /// <param name="RawLeadMs">Raw 通道比钩子通道领先的时长。</param>
    /// <param name="RawEventsSinceHook">自钩子最后一次事件以来收到的 Raw 事件数。</param>
    /// <param name="DivergenceSpanMs">分歧已持续的时长（第一个计数事件到现在）；未知为 -1。</param>
    public readonly record struct Decision(
        LivenessVerdict Verdict,
        long HookAgeMs,
        long RawAgeMs,
        long RawLeadMs,
        int RawEventsSinceHook,
        long DivergenceSpanMs = -1)
    {
        public bool ShouldReinstall => Verdict == LivenessVerdict.HookDead;
    }

    /// <param name="nowMs">当前单调时刻（毫秒）。</param>
    /// <param name="hookReferenceMs">钩子最后一次事件时刻；从未收到事件时传安装时刻，未知传 -1。</param>
    /// <param name="rawLastMs">Raw Input 最后一次事件时刻；从未收到传 -1。</param>
    /// <param name="rawEventsSinceHook">钩子静默超过阈值**之后**到达的 Raw 事件数（口径由调用方保证）。</param>
    /// <param name="silenceThresholdMs">钩子静默阈值（默认 5000 ms）。</param>
    /// <param name="firstRawEventSinceHookMs">
    /// 第一个"计数事件"的时刻（与 <paramref name="rawEventsSinceHook"/> 同一个口径）；未知传 -1。
    /// 传 -1 表示调用方没有提供这个证据，此时不施加持续时间要求 —— **InputHost 必须提供它**。
    /// </param>
    /// <param name="inputOnOurDesktop">
    /// 当前输入是否落在本进程所在的桌面（默认 true）。false 表示锁屏 / UAC 安全桌面 / 会话切换中，
    /// 这时不做任何判定（见 <see cref="LivenessVerdict.SessionNotOurs"/>）。
    /// </param>
    public static Decision Decide(
        long nowMs,
        long hookReferenceMs,
        long rawLastMs,
        int rawEventsSinceHook,
        int silenceThresholdMs,
        long firstRawEventSinceHookMs = -1,
        bool inputOnOurDesktop = true)
    {
        if (hookReferenceMs < 0 || rawLastMs < 0)
            return new Decision(LivenessVerdict.NoSignal, -1, -1, -1, rawEventsSinceHook);

        long hookAge = nowMs - hookReferenceMs;
        long rawAge = nowMs - rawLastMs;
        long rawLead = rawLastMs - hookReferenceMs;
        long span = firstRawEventSinceHookMs < 0 ? -1 : nowMs - firstRawEventSinceHookMs;

        // 条件 0：输入桌面不是我们的 —— 这段输入不可能送给我们的钩子，什么都不判定。
        // 这一条必须排在最前面：它是"回到电脑前敲几个键"那类误判的根因（真机 5 次里有 2 次如此）。
        if (!inputOnOurDesktop)
            return new Decision(LivenessVerdict.SessionNotOurs, hookAge, rawAge, rawLead, rawEventsSinceHook, span);

        // 条件 1：Raw 通道自己还新鲜。若它同样静默，说明整台机器没人动，
        // "输入发生了但钩子没看到"这件事根本无从谈起 —— 此时绝不判定。
        if (rawAge > silenceThresholdMs)
            return new Decision(LivenessVerdict.NoSignal, hookAge, rawAge, rawLead, rawEventsSinceHook, span);

        // 条件 2：Raw 通道领先钩子通道整整一个阈值（而不是"最后一次 Raw 恰好比钩子新"）。
        if (rawLead <= silenceThresholdMs)
            return new Decision(LivenessVerdict.NoSignal, hookAge, rawAge, rawLead, rawEventsSinceHook, span);

        // 条件 3：证据要够多。见 MinimumRawEventsSinceHook 的说明。
        if (rawEventsSinceHook < MinimumRawEventsSinceHook)
            return new Decision(LivenessVerdict.RawAheadButThin, hookAge, rawAge, rawLead, rawEventsSinceHook, span);

        // 条件 4：分歧要持续（span 未知时不施加这条，见参数说明）。
        if (span >= 0 && span < MinimumDivergenceSpanMs)
            return new Decision(LivenessVerdict.RawAheadTooBrief, hookAge, rawAge, rawLead, rawEventsSinceHook, span);

        return new Decision(LivenessVerdict.HookDead, hookAge, rawAge, rawLead, rawEventsSinceHook, span);
    }
}
