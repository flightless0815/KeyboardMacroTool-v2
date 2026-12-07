using Kmt.Core.Keys;
using Kmt.Core.Model;

namespace Kmt.Core.Triggers;

/// <summary>一次按键判定结果。MacroIndex 为 -1 表示没有宏被触发。</summary>
public readonly record struct TriggerDecision(int MacroIndex, bool Swallow, bool LeaderSwallow = false,
    bool HeldForLonger = false, int HeldMacroIndex = -1)
{
    public static readonly TriggerDecision None = new(-1, false);

    /// <summary>没有宏触发，但这个键要被吞掉（序列宏的 leader 抢占）。</summary>
    public static readonly TriggerDecision SwallowWithoutTrigger = new(-1, true, true);

    /// <summary>
    /// 有一条宏已经**完成匹配**，但因为"还有更长候选活着"而被扣住没触发 —— 键要吞掉，
    /// 等修饰键放开 / 超时再取最长结算（见 <see cref="TriggerEngine.OnKeyUp"/> 与 `HOLD_WAIT` 日志）。
    /// </summary>
    public static readonly TriggerDecision HoldForLonger = new(-1, true, false, HeldForLonger: true);

    /// <summary>
    /// 与 <see cref="HoldForLonger"/> 相同，但**带上被扣住的那条宏**（<see cref="HeldMacroIndex"/>）。
    /// <see cref="MacroIndex"/> 保持 -1：它表示"没有触发"，触发判定一律看 <see cref="Fired"/>。
    /// 没有这个下标，`HOLD_WAIT` 日志只能写"宏「?」"—— 而"按了没反应"的诊断全靠那一行。
    /// </summary>
    public static TriggerDecision Hold(int macroIndex) => new(-1, true, false, HeldForLonger: true, HeldMacroIndex: macroIndex);

    public bool Fired => MacroIndex >= 0;
}

/// <summary>
/// 触发判定引擎：持有按下集合与顺序进度，逐键判定。
///
/// 线程约定：只在钩子线程内使用，不加锁。状态可被整体重置（<see cref="ResetInputState"/>），
/// 用于钩子重装、睡眠恢复、会话解锁等场景 —— 旧实现缺失这条恢复路径，是"按键卡住"的根因之一。
/// </summary>
public sealed class TriggerEngine
{
    private CompiledMacroSet _set = CompiledMacroSet.Empty;
    private int[] _progress = Array.Empty<int>();
    private long[] _lastStepMs = Array.Empty<long>();

    /// <summary>
    /// 严格模式（非完全匹配=关）的"**本次作废**"标记：从保持键全部按下起，按到了任何不是
    /// "当前期待步骤"的普通按键，这条宏这一次就不能再触发了（直到保持键/全部键松开或超时）。
    ///
    /// 为什么必须有它（使用者实测的根因）：`partialMatch` 这个开关以前只作用于全按模式，
    /// 顺序宏完全没用上 —— 于是按 `copilot+j` 时 `MC` 并没有被过滤掉，敲到 `m,c` 照样触发。
    /// </summary>
    private bool[] _dead = Array.Empty<bool>();

    /// <summary>作废发生的时刻（"距上次按键超过该宏顺序超时"就从这里算）。</summary>
    private long[] _deadMs = Array.Empty<long>();

    /// <summary>
    /// 全按模式：**已满足但被扣住**（还有更长候选没被排除）的那些宏。
    /// 组合键没有"进度"可存，扣住的状态只能单独记一位，否则扣住之后就永远没有结算的入口。
    /// </summary>
    private bool[] _allPending = Array.Empty<bool>();

    private readonly PressedKeys _pressed = new();

    /// <summary>
    /// 影子按下集合（S6）：<see cref="ResetInputState"/> 清空 <see cref="_pressed"/> 之前照的相。
    /// 预分配、只用位图操作，钩子线程上零分配。
    /// </summary>
    private readonly PressedKeys _shadow = new();

    /// <summary>全局宏开关（「启用宏」；由引擎在运行期切换，**不进配置**）。</summary>
    public bool MacrosActive { get; set; } = true;

    /// <summary>
    /// 这条宏现在能不能判定：单宏开关必须开着，且（全局开关开着 **或** 这条宏是豁免动作）。
    ///
    /// 豁免只给引擎原生动作（`toggle_all`）—— 否则"关闭宏"这个动作自己也被关掉，开关就只能关不能开。
    /// 全局开关关掉时普通宏**完全不判定**：连 leader 抢占与吞键都停（否则关了宏还在吞键更糟）。
    /// </summary>
    private bool MacroRunnable(MacroDefinition macro) =>
        macro.Enabled && (MacrosActive || macro.IgnoresGlobalSwitch);

    public CompiledMacroSet Set => _set;

    public int PressedCount => _pressed.Count;

    /// <summary>最近一次构建宏集合时产生的告警（无法编译的宏等）。</summary>
    public IReadOnlyList<string> LastWarnings => _lastWarnings;
    private List<string> _lastWarnings = new();

    /// <summary>
    /// 诊断挂钩：触发键已按下、但严格匹配被额外的按下键破坏时回调（宏下标, 人类可读原因）。
    /// 这类"按键集合被污染"正是旧版卡键与漏触发的成因，必须能留下证据。
    /// 只有在罕见失败路径上才会调用，不影响热路径。
    /// </summary>
    public Action<int, string>? MatchRejected { get; set; }

    /// <summary>诊断挂钩：收到某个键的释放事件，但该键并不在按下集合里（事件流失去同步的信号）。</summary>
    public Action<int>? KeyUpWithoutDown { get; set; }

    /// <summary>用新的配置重建宏集合。会清空输入状态，避免跨越配置切换的残留状态。</summary>
    public void Reload(IReadOnlyList<MacroDefinition> macros)
    {
        var warnings = new List<string>();
        var compiled = CompiledMacroSet.Build(macros, warnings);
        _set = compiled;
        _lastWarnings = warnings;
        _progress = new int[compiled.Count];
        _lastStepMs = new long[compiled.Count];
        _dead = new bool[compiled.Count];
        _deadMs = new long[compiled.Count];
        _allPending = new bool[compiled.Count];
        ResetInputState();
    }

    /// <summary>
    /// 处理一次按键按下。<paramref name="nowMs"/> 为单调时钟毫秒值。
    /// </summary>
    public TriggerDecision OnKeyDown(int virtualKey, long nowMs)
    {
        bool isNewPress = _pressed.Add(virtualKey);

        // 判定与结算类工作必须在"这个键没有宏关心"的早退**之前**做：
        // 一个谁都不关心的按键（例如序列里打错的 x）同样会把严格模式的候选整条作废、
        // 或者让被扣住的那条不再有人挡着 —— 它正等着这一刻结算。
        if (isNewPress) RejectStrictBreakers(virtualKey, nowMs);
        ClearStaleDeadFlags(nowMs);

        TriggerDecision settledNow = FlushUnblockedHolds(nowMs);
        if (settledNow.Fired) return settledNow;

        var set = _set;
        if (!set.IsInteresting(virtualKey)) return TriggerDecision.None;

        int[] candidates = set.CandidatesFor(virtualKey);

        // leader 抢占要在判定**之前**算：判定会推进进度，而"期待的下一个步骤键"用的是推进前的进度。
        bool leaderSwallow = ShouldSwallowForSequenceLeader(virtualKey, candidates);

        // 本轮里有没有宏"完成但被扣住"：有的话这个键仍要吞掉（否则 leader 会被系统看见）。
        bool heldPending = false;
        bool heldSwallow = false;
        int heldMacroIndex = -1;

        // 本轮刚好完成的顺序宏。**判定推迟到所有候选都推进完之后**：
        // 同一按键上，更长的候选可能排在更短的后面（MC 在 comic 前面就是这么配的），
        // 先判定就会看不见它 —— 于是短的那条抢跑（实测被回归测试抓到）。
        int completedIndex = -1;
        int completedSteps = 0;
        bool completedSwallow = false;

        for (int c = 0; c < candidates.Length; c++)
        {
            int index = candidates[c];
            var macro = set.Macros[index];
            if (!MacroRunnable(macro)) continue;

            // 长按产生的自动重复不应重复触发，也不应推进顺序进度。
            // 旧实现靠 50ms 防抖掩盖这一点，这里显式判掉。
            if (!isNewPress) continue;

            var trigger = macro.Trigger;
            if (trigger is null || !trigger.IsUsable) continue;

            // 严格模式下被外来键作废的那条：这一轮不再推进、不再命中（它已经不是这次的候选了）。
            if (_dead[index]) continue;

            if (trigger.Mode == TriggerMode.All)
            {
                if (!ContainsRequiredKey(trigger.RequiredKeys, virtualKey)) continue;

                bool matched = AllModeSatisfied(trigger);

                if (matched)
                {
                    // 全按宏同样"有更长候选就扣住"（例如按着 ctrl+alt 时，ctrl+alt+m 还有可能成局）。
                    // 判据：更长候选的键集合里没混进别的键 —— 那样它就已经不可能成局了。
                    if (HasLiveAllExtender(index))
                    {
                        // 扣住的标记必须单独记一位：组合键没有"进度"可存，不记的话
                        // "等松开再结算"就没有任何入口 —— 这次触发会彻底丢掉（实测缺陷）。
                        _allPending[index] = true;
                        heldPending = true;
                        heldSwallow |= trigger.SwallowTriggerKey || leaderSwallow;
                        heldMacroIndex = index;
                        continue;
                    }

                    // 走 Fire：它会顺手把"别的已凑齐/被扣住的"一起清掉 ——
                    // 全按这里以前直接构造返回值，于是被扣住的短宏会在松手时再冒出来一次（实测）。
                    return Fire(index, leaderSwallow);
                }

                // 只有"必需键已经全部按下、但仍然没能触发"才是真正的异常（按下集合里混入了额外按键）。
                // 组合键在按下第一个、第二个键时必然不满足条件，那是正常进度，不该计入异常。
                if (_pressed.ContainsAll(trigger.RequiredKeys))
                {
                    MatchRejected?.Invoke(index, DescribeRejection(macro, virtualKey));
                }
            }
            else
            {
                if (!AllHeld(trigger.HeldKeys))
                {
                    _progress[index] = 0;
                    _lastStepMs[index] = 0;
                    continue;
                }

                // 已经凑齐的那条：保持"已完成待结算"，**别**因为它后面的按键恰好又匹配第一步就把它打回原形。
                // 否则 `m,c,o` 松手会命中 MC，而 `m,c,o,m` 松手什么都不命中 —— 同一种输入两种结果（实测口径不一致）。
                if (_progress[index] >= trigger.Steps.Length) continue;

                int step = _progress[index];
                if (step < 0) step = 0;

                // 进度超时：让 SeqTimeout 真正生效。
                if (step > 0 && nowMs - _lastStepMs[index] > trigger.SequenceTimeoutMs)
                {
                    step = 0;
                    _progress[index] = 0;
                }

                if (KeyCatalog.Matches(trigger.Steps[step], virtualKey))
                {
                    step++;
                    if (step >= trigger.Steps.Length)
                    {
                        // **完成**：先记下"已完成"，判定推迟到循环之后（见上面 completedIndex 的注释）。
                        _progress[index] = step;
                        _lastStepMs[index] = nowMs;

                        if (trigger.Steps.Length > completedSteps)
                        {
                            completedSteps = trigger.Steps.Length;
                            completedIndex = index;
                            completedSwallow = trigger.SwallowTriggerKey || leaderSwallow;
                        }

                        continue;
                    }

                    _progress[index] = step;
                    _lastStepMs[index] = nowMs;
                }
            }
        }

        // 顺序宏的完成判定：这时所有候选的进度都推进过了，"更长候选还活着吗"才问得准。
        if (completedIndex >= 0)
        {
            if (HasLiveHolder(completedIndex))
            {
                // 让位：保持"已完成"，等修饰键放开 / 全部键放开 / 超时再按最长结算。
                heldPending = true;
                heldSwallow |= completedSwallow;
                heldMacroIndex = completedIndex;
            }
            else
            {
                return Fire(completedIndex, leaderSwallow);
            }
        }

        // 有宏"完成/满足但被扣住"：这个键必须吞掉（和 leader 抢占同理），否则系统会看见它。
        if (heldPending) return heldSwallow ? TriggerDecision.Hold(heldMacroIndex) : TriggerDecision.None;

        return leaderSwallow ? TriggerDecision.SwallowWithoutTrigger : TriggerDecision.None;
    }

    /// <summary>
    /// 严格模式（非完全匹配=关）的核心：**按到了不是"当前期待步骤"的普通按键 → 这条宏本次作废**。
    ///
    /// 判据的每一半都有理由：
    ///  · 只在"保持键已经全部按下"之后才算 —— 否则随手按的键会把还没开始的宏一起作废；
    ///  · 保持键本身不算外来键（它们正是这条宏的 leader）；
    ///  · 不属于保持键的普通修饰键（Ctrl/Alt/Shift/Win）不算 —— 它们是"环境"，不是输入流；
    ///  · 已经凑齐（进度到底）的不作废 —— 它是靠一串干净的输入挣来的，后面的手抖不该把它抹掉
    ///    （它有没有机会触发由"更长候选"与结算那一刻决定）。
    ///
    /// 使用者原话："我按下 copilot+j 的时候应该就把 MC 的配置过滤掉了" —— 这条就是那个过滤。
    /// </summary>
    private void RejectStrictBreakers(int virtualKey, long nowMs)
    {
        for (int i = 0; i < _set.Count; i++)
        {
            var macro = _set.Macros[i];
            var trigger = macro.Trigger;

            if (trigger is null || !trigger.IsUsable) continue;
            if (trigger.Mode != TriggerMode.Sequence) continue;   // 全按按键位状态判定，不引入作废
            if (trigger.PartialMatch) continue;                    // 宽松：外来键忽略，不作废
            if (!MacroRunnable(macro)) continue;
            if (_dead[i]) continue;

            if (!AllHeld(trigger.HeldKeys)) continue;              // 会话还没开始
            if (IsInHeldKeys(trigger.HeldKeys, virtualKey)) continue;
            if (KeyCatalog.IsPlainModifier(virtualKey)) continue;

            int step = _progress[i];
            if (step >= trigger.Steps.Length) continue;            // 已经凑齐：保护
            if (step < 0) step = 0;
            if (KeyCatalog.Matches(trigger.Steps[step], virtualKey)) continue;   // 正是期待的步骤键

            _dead[i] = true;
            _deadMs[i] = nowMs;
            _progress[i] = 0;
            _lastStepMs[i] = 0;
        }
    }

    /// <summary>
    /// 清掉"过期"的作废标记：保持键已经不是全都按着了，或距上次按键超过这条宏自己的顺序超时。
    /// 与进度重置同一个边界 —— 使用者不用松手就能重来一次。
    /// </summary>
    private void ClearStaleDeadFlags(long nowMs)
    {
        if (_pressed.Count == 0)
        {
            if (_dead.Length > 0) Array.Clear(_dead, 0, _dead.Length);
            if (_deadMs.Length > 0) Array.Clear(_deadMs, 0, _deadMs.Length);
            return;
        }

        for (int i = 0; i < _dead.Length; i++)
        {
            if (!_dead[i]) continue;

            var trigger = _set.Macros[i].Trigger;
            if (trigger is null || trigger.Mode != TriggerMode.Sequence)
            {
                _dead[i] = false;
                continue;
            }

            if (!AllHeld(trigger.HeldKeys) || nowMs - _deadMs[i] > trigger.SequenceTimeoutMs)
            {
                _dead[i] = false;
                _deadMs[i] = 0;
            }
        }
    }

    /// <summary>
    /// 还有"更长候选"挡着这条宏吗（顺序宏）：那条更长的宏**仍然活着**、而且它的进度已经消费到
    /// "把短宏的步骤整段包含进去"的那个位置。
    ///
    /// 与旧版（只认前缀）的差别是这一轮的核心修正：`comic = …+j+m+c+o+m+i+c` 与 `MC = …+m+c`
    /// 不再是"无关的两条"—— 按到第 3 个键时 comic 的进度正好是 3，窗口 `[m,c]` 落在它身上，
    /// 于是 MC 让位；敲完 comic 只触发 comic（旧版在这里双触发）。
    /// </summary>
    private bool HasLiveHolder(int index)
    {
        var windows = _set.SequenceWindowsFor(index);
        if (windows.Length == 0) return false;

        for (int w = 0; w < windows.Length; w++)
        {
            int other = windows[w].Index;
            if ((uint)other >= (uint)_set.Count || _dead[other]) continue;
            if (_progress[other] < windows[w].EndOffset) continue;   // 还没消费到那个窗口

            var macro = _set.Macros[other];
            var trigger = macro.Trigger;
            if (trigger is null || !trigger.IsUsable) continue;
            if (!MacroRunnable(macro)) continue;
            if (!AllHeld(trigger.HeldKeys)) continue;

            // 它自己已经凑齐 → 由"最长优先"负责，不算"被谁挡着"。
            if (_progress[other] >= trigger.Steps.Length) continue;

            return true;
        }

        return false;
    }

    /// <summary>还有"更长候选"活着吗（全按宏）：它的键集合里没混进别的键 —— 那样它就不可能成局了。</summary>
    private bool HasLiveAllExtender(int index)
    {
        int[] extenders = _set.ExtendersFor(index);

        for (int e = 0; e < extenders.Length; e++)
        {
            var macro = _set.Macros[extenders[e]];
            var trigger = macro.Trigger;
            if (trigger is null || !trigger.IsUsable) continue;
            if (!MacroRunnable(macro)) continue;

            if (_pressed.AllWithin(trigger.RequiredKeys)) return true;
        }

        return false;
    }

    /// <summary>
    /// 按键事件上的结算（三条出口，取先到的一条）：
    ///  · 顺序宏：已完成、但**没有更长候选挡着**了（或自己超时）→ 按最长结算；
    ///  · 全按宏：已满足被扣住、而更长候选都**被排除**了（按下了不属于它的键）→ 按最长结算；
    ///  · 什么都没有 → 不结算。
    /// </summary>
    private TriggerDecision FlushUnblockedHolds(long nowMs)
    {
        int best = -1;
        int bestSteps = -1;

        for (int i = 0; i < _set.Count; i++)
        {
            var trigger = _set.Macros[i].Trigger;
            if (trigger is null || trigger.Mode != TriggerMode.Sequence) continue;
            if (_dead[i]) continue;
            if (_progress[i] < trigger.Steps.Length || trigger.Steps.Length == 0) continue;

            bool live = HasLiveHolder(i);
            bool expired = nowMs - _lastStepMs[i] > trigger.SequenceTimeoutMs;
            if (live && !expired) continue;

            if (trigger.Steps.Length > bestSteps) { bestSteps = trigger.Steps.Length; best = i; }
        }

        if (best < 0) best = PickFlushableAll();

        return best >= 0 ? Fire(best) : TriggerDecision.None;
    }

    /// <summary>
    /// 扣住的全按宏里，有没有"更长候选都已经被排除"的：有就返回最长的那条（同长取列表靠前者）。
    /// 顺带把已经不满足的扣住标记清掉（例如那个键已经松开）。
    /// </summary>
    private int PickFlushableAll()
    {
        int best = -1;
        int bestKeys = -1;

        for (int i = 0; i < _allPending.Length; i++)
        {
            if (!_allPending[i]) continue;

            var macro = _set.Macros[i];
            var trigger = macro.Trigger;
            if (trigger is null || trigger.Mode != TriggerMode.All) { _allPending[i] = false; continue; }
            if (!MacroRunnable(macro)) { _allPending[i] = false; continue; }

            // "还按着它的键"就够了：严格模式下多按一个外来键会让"完全相同"不再成立，
            // 但那正是这一刻要结算的情形（外来键把更长候选排除了）。
            if (!_pressed.ContainsAll(trigger.RequiredKeys)) { _allPending[i] = false; continue; }
            if (HasLiveAllExtender(i)) continue;

            if (trigger.RequiredKeys.Length > bestKeys) { bestKeys = trigger.RequiredKeys.Length; best = i; }
        }

        return best;
    }

    /// <summary>
    /// 修饰键放开（或全部键都放开了）时结算被扣住的顺序宏：**最长优先，同长度取列表靠前者**。
    /// </summary>
    private TriggerDecision PickPendingSequence(int releasedKey, bool allReleased)
    {
        int best = -1;
        int bestSteps = -1;

        for (int i = 0; i < _set.Count; i++)
        {
            var trigger = _set.Macros[i].Trigger;
            if (trigger is null || trigger.Mode != TriggerMode.Sequence) continue;
            if (_dead[i]) continue;
            if (_progress[i] < trigger.Steps.Length || trigger.Steps.Length == 0) continue;
            if (!allReleased && !IsInHeldKeys(trigger.HeldKeys, releasedKey)) continue;

            // 严格大于：同长度时保留先遇到的那条（＝列表靠前者，与决策 B 的口径一致）
            if (trigger.Steps.Length > bestSteps) { bestSteps = trigger.Steps.Length; best = i; }
        }

        return best >= 0 ? Fire(best) : TriggerDecision.None;
    }

    /// <summary>
    /// 扣住的**全按宏**在这一刻结算：松开的是它的键之一，或所有键都松开了。
    /// 必须单独有一条路 —— 顺序宏的结算只看自身的键，够不着组合键。
    /// </summary>
    private TriggerDecision PickPendingAll(int releasedKey, bool allReleased)
    {
        int best = -1;
        int bestKeys = -1;

        for (int i = 0; i < _allPending.Length; i++)
        {
            if (!_allPending[i]) continue;

            var trigger = _set.Macros[i].Trigger;
            if (trigger is null || trigger.Mode != TriggerMode.All) { _allPending[i] = false; continue; }
            if (!allReleased && !ContainsRequiredKey(trigger.RequiredKeys, releasedKey)) continue;

            if (trigger.RequiredKeys.Length > bestKeys) { bestKeys = trigger.RequiredKeys.Length; best = i; }
        }

        return best >= 0 ? Fire(best) : TriggerDecision.None;
    }

    /// <summary>结算一条宏：清掉它的进度、**顺带清掉同一次操作里其它"已完成待结算"的宏**，返回命中。</summary>
    private TriggerDecision Fire(int index, bool leaderSwallow = false)
    {
        var trigger = _set.Macros[index].Trigger;
        bool swallow = (trigger?.SwallowTriggerKey ?? false) || leaderSwallow;

        // 为什么要把别的待结算一起清掉：`comic` 命中之后，被它"包含"的 `MC` 仍停在已完成状态，
        // 放开修饰键时会再结算一次 —— 用户只按了一个组合，不该出两条宏（实测被回归测试抓到）。
        // 全按那边同理：被扣住的组合键也要一并撤掉，否则它会在松手时又冒出来一次。
        for (int i = 0; i < _set.Count; i++)
        {
            _allPending[i] = false;

            var other = _set.Macros[i].Trigger;
            if (other is null || other.Mode != TriggerMode.Sequence) continue;
            if (i != index && _progress[i] < other.Steps.Length) continue;

            _progress[i] = 0;
            _lastStepMs[i] = 0;
        }

        return new TriggerDecision(index, swallow, leaderSwallow);
    }

    /// <summary>
    /// 当前按下集合的快照（升序）。**只在延迟窗口打开时调用**（一次一个组合），允许分配。
    /// 用来知道"这个组合里除了那个具体键，还有哪些键是用户按着的" —— 回放时要把它们一起还给系统。
    /// </summary>
    public int[] SnapshotPressed() => _pressed.ToArray();

    /// <summary>
    /// 序列宏的 **leader 抢占**：该不该把当前这个键吞掉，让系统看不到它。
    ///
    /// 为什么需要它（实测缺陷）：原来只在"判定成功的那一刻"吞掉触发键，于是序列宏的 leader
    /// （例如 <c>win+Lshift+copilot</c>）在按下时还没成局，**原样发给了系统** ——
    /// Windows 收到 win+shift+F23 就弹出 Copilot/搜索，顺序本身的 m、c 也被打进那个窗口。
    /// 也就是说"屏蔽原热键"这个开关对序列宏形同虚设。
    ///
    /// 三条规则（都在钩子线程上，不分配内存）：
    ///  1. **具体键**（非普通修饰键，例如 Copilot/F23）：只要当前按下的键还都落在这个宏的保持键组合里，
    ///     就在它按下的那一刻吞掉。必须这么早吞 —— 等组合凑齐再吞，F23 已经发给系统，Copilot 已经弹出来了。
    ///  2. **保持键已齐**：把该宏"期待的下一个步骤键"也吞掉（否则它会漏进当前窗口）。
    ///  3. 普通修饰键（Ctrl/Shift/Alt/Win）单独按下**绝不吞** —— 否则 Win+E、Ctrl+C 这些日常操作全废。
    ///
    /// 代价（有意接受）：leader 里先按下的普通修饰键，其按下事件已经发给系统，无法回收；
    /// 因此系统会看到"Win 按下 + Shift 按下"（没有 F23），不会有 Win 组合动作，
    /// 但也不会弹开始菜单 —— 开始菜单只在 Win 单独按下又松开时出现。
    /// </summary>
    private bool ShouldSwallowForSequenceLeader(int virtualKey, int[] candidates)
    {
        var set = _set;

        for (int c = 0; c < candidates.Length; c++)
        {
            var macro = set.Macros[candidates[c]];
            if (!MacroRunnable(macro)) continue;

            var trigger = macro.Trigger;
            if (trigger is null || !trigger.IsUsable) continue;

            // 已经被严格模式作废的那条不再抢键：用户已经在打别的东西了，扣住只会帮倒忙。
            if (_dead[candidates[c]]) continue;

            if (trigger.Mode == TriggerMode.All)
            {
                // **全按宏的 leader 同样要抢**（2026-09-23 修）：`copilot+o` 这类组合里按下 Copilot 那一刻，
                // 若放给系统，Copilot 的原生面板会先弹出来 —— 组合键还没按完，副产物已经出现。
                // 判据与顺序宏对齐：这个键是必需键之一、不是普通修饰键、这条组合还没被满足（满足了主循环会
                // 直接 Fire）、并且没有"作废它"的额外按键（严格模式下多按一个键就已经不可能成局，此时必须放行）。
                if (IsInHeldKeys(trigger.RequiredKeys, virtualKey) &&
                    KeyCatalog.IsConcreteKey(virtualKey) &&
                    (trigger.PartialMatch || _pressed.AllWithin(trigger.RequiredKeys)) &&
                    !AllModeSatisfied(trigger))
                {
                    return true;
                }

                continue;
            }

            if (trigger.Mode != TriggerMode.Sequence) continue;

            if (IsInHeldKeys(trigger.HeldKeys, virtualKey))
            {
                if (!KeyCatalog.IsPlainModifier(virtualKey) && _pressed.AllWithin(trigger.HeldKeys)) return true;
                continue;
            }

            if (!_pressed.ContainsAll(trigger.HeldKeys)) continue;

            int step = _progress[candidates[c]];
            if (step >= 0 && step < trigger.Steps.Length && KeyCatalog.Matches(trigger.Steps[step], virtualKey))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInHeldKeys(int[] heldKeys, int virtualKey)
    {
        foreach (int held in heldKeys)
        {
            if (KeyCatalog.Matches(held, virtualKey)) return true;
        }

        return false;
    }

    /// <summary>
    /// 处理一次按键释放：更新按下集合、**结算被扣住的顺序宏**，并在修饰键释放时重置相关顺序进度。
    ///
    /// 顺序很重要：必须先结算再清进度 —— 清零会把"已完成但被扣住"的那条一起抹掉，顺序反了就永远结算不出来。
    /// 返回值：这次释放在此结算出的命中（没有则 <see cref="TriggerDecision.None"/>）。
    /// </summary>
    public TriggerDecision OnKeyUp(int virtualKey)
    {
        bool wasDown = _pressed.Remove(virtualKey);
        if (!wasDown)
        {
            // S6：影子集合里有的键，是我们自己在 ResetInputState 里抹掉的按下 ——
            // 它的抬起是合法的收尾，不计入 keyUpsWithoutDown（只把它从影子里摘掉）。
            if (!_shadow.Remove(virtualKey)) KeyUpWithoutDown?.Invoke(virtualKey);
        }
        else if (_shadow.Count > 0)
        {
            _shadow.Remove(virtualKey);   // 正常抬起：影子只保留"被抹掉、还没抬起来"的那批
        }

        // 保持键被放开（或所有键都放开了）→ 把扣住的那些按最长优先结算。
        TriggerDecision settled = PickPendingSequence(virtualKey, allReleased: _pressed.Count == 0);

        // 顺序宏没结算出东西，再看被扣住的全按宏（组合键的结算入口只有这一条）。
        if (!settled.Fired) settled = PickPendingAll(virtualKey, allReleased: _pressed.Count == 0);

        if (_pressed.Count == 0)
        {
            // 全部松开了：这一轮输入到此结束，严格模式的作废标记也一起清掉。
            if (_dead.Length > 0) Array.Clear(_dead, 0, _dead.Length);
            if (_deadMs.Length > 0) Array.Clear(_deadMs, 0, _deadMs.Length);
            if (_allPending.Length > 0) Array.Clear(_allPending, 0, _allPending.Length);
        }

        if (!KeyCatalog.IsModifier(virtualKey)) return settled;

        var set = _set;
        for (int i = 0; i < set.Count; i++)
        {
            var trigger = set.Macros[i].Trigger;
            if (trigger is null || trigger.Mode != TriggerMode.Sequence) continue;

            foreach (int held in trigger.HeldKeys)
            {
                if (KeyCatalog.Matches(held, virtualKey))
                {
                    _progress[i] = 0;
                    _lastStepMs[i] = 0;
                    _dead[i] = false;          // 保持键松开了 → 这一次的作废到此为止
                    _deadMs[i] = 0;
                    break;
                }
            }
        }

        return settled;
    }

    /// <summary>清空全部输入状态（钩子重装 / 睡眠恢复 / 会话解锁 / 切套后必须调用）。</summary>
    public void ResetInputState()
    {
        // S6（0.2.0）：清空之前先把"物理上还按着"的键照进影子集合。
        // 清空之后它们的抬起事件仍会到达 —— 那不是"没按下过的抬起"，而是我们自己把按下记录
        // 抹掉了。最典型的形态是 Alt+Tab：前台变化 → 切套 → 清空（含仍按着的 Alt）→
        // Alt 抬起被判成 up-without-down（实测单场 421 次，让这条"应为 0"的判据彻底失效）。
        _pressed.CopyTo(_shadow);

        _pressed.Clear();
        if (_progress.Length > 0) Array.Clear(_progress, 0, _progress.Length);
        if (_lastStepMs.Length > 0) Array.Clear(_lastStepMs, 0, _lastStepMs.Length);
        if (_dead.Length > 0) Array.Clear(_dead, 0, _dead.Length);
        if (_deadMs.Length > 0) Array.Clear(_deadMs, 0, _deadMs.Length);
        if (_allPending.Length > 0) Array.Clear(_allPending, 0, _allPending.Length);
    }

    private bool AllHeld(int[] heldKeys)
    {
        foreach (int key in heldKeys)
        {
            if (!_pressed.ContainsMatching(key)) return false;
        }
        return true;
    }

    /// <summary>全按模式的判定：严格＝按下集合与键集合完全相同；非完全匹配＝按下集合包含键集合。</summary>
    private bool AllModeSatisfied(TriggerSpec trigger) =>
        trigger.PartialMatch
            ? _pressed.ContainsAll(trigger.RequiredKeys)
            : _pressed.SetEqualsSemantic(trigger.RequiredKeys);

    private static bool ContainsRequiredKey(int[] requiredKeys, int virtualKey)
    {
        foreach (int required in requiredKeys)
        {
            if (KeyCatalog.Matches(required, virtualKey)) return true;
        }
        return false;
    }

    /// <summary>只在匹配失败时调用，因此可以放心分配字符串。</summary>
    private string DescribeRejection(MacroDefinition macro, int virtualKey)
    {
        var required = macro.Trigger?.RequiredKeys ?? Array.Empty<int>();
        int matchedCount = 0;
        foreach (int key in required)
        {
            if (_pressed.ContainsMatching(key)) matchedCount++;
        }

        string pressedText = _pressed.Format();
        return $"宏「{macro.Name}」热键「{macro.TriggerText}」" +
               $"（模式={(macro.Trigger?.PartialMatch == true ? "非完全匹配" : "严格")}，" +
               $"必需 {required.Length} 键、已按下其中 {matchedCount} 键，" +
               $"触发键 {KeyCatalog.Format(virtualKey)}，当前按下集合 [{pressedText}]）";
    }
}
