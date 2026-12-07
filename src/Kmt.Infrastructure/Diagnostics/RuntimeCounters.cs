namespace Kmt.Infrastructure.Diagnostics;

/// <summary>
/// 钩子安装/重装的原因（0.1.5）。
///
/// 为什么要把"计划内"单独拆出来：0.1.4 起，输入桌面回来（锁屏/UAC/会话切换结束）时我们会
/// **主动**重装一次钩子，而它和"钩子被系统摘除、被看门狗救回"记进了同一个 hookReinstalls ——
/// 于是真机上 2.6 小时显示"重装 4 次"，其中只有 1 次是钩子真被摘（另外 3 次是我们自己做的）。
/// M1 的判读口径写的是"钩子重装应为 0"，被这一条污染后就失去了意义。
/// </summary>
public enum HookInstallReason
{
    /// <summary>启动时的首次安装。</summary>
    Startup,

    /// <summary>看门狗判定"钩子被系统摘除"后的自愈重装 —— 唯一计入 <see cref="RuntimeCounters.HookReinstalls"/> 的一种。</summary>
    WatchedDrop,

    /// <summary>计划内重装：输入桌面回来 / 系统从睡眠恢复 / 手动请求。我们主动做的，不是"钩子被摘"。</summary>
    Planned,
}

/// <summary>
/// 运行计数：M1 的验收完全依赖"事后判读"，所以每个关键事件都必须留下数字。
/// 全部用 <see cref="Interlocked"/> 更新：钩子线程只做一次原子加，不做锁、不分配内存。
/// </summary>
public sealed class RuntimeCounters
{
    private long _hookInstalls;
    private long _hookReinstalls;
    private long _hookPlannedReinstalls;
    private long _keyEvents;
    private long _callbacks;
    private long _triggersFired;
    private long _swallowedKeys;
    private long _rawInputEvents;
    private long _configReloads;
    private long _pluginLoadFailures;
    private long _maxCallbackMicros;
    private long _slowCallbacks;
    private long _stateResetsByInvalidation;
    private long _stateResetsByAppSetSwitch;
    private long _injectionFailures;
    private long _inputThreadFaults;
    private long _inputThreadRebuilds;
    private long _matchRejections;
    private long _keyUpsWithoutDown;
    private long _livenessRacesIgnored;
    private long _livenessBriefIgnored;
    private long _livenessSessionIgnored;
    private long _inputDesktopAway;
    private long _inputDesktopReturns;
    private long _inputDesktopUnknown;
    private long _rawEventsWithoutVKey;

    /// <summary>
    /// 回调耗时直方图（微秒）。验收要判的是 p99，而只记录最大值无法反映分布，
    /// 因此按固定分桶统计；钩子线程只做一次原子自增。
    /// </summary>
    public const int BucketCount = 8;

    private static readonly double[] BucketUpperBoundsMicros = { 50, 100, 200, 500, 1000, 2000, 5000, double.MaxValue };

    private readonly long[] _callbackBuckets = new long[BucketCount];

    public long HookInstalls => Interlocked.Read(ref _hookInstalls);
    public long HookReinstalls => Interlocked.Read(ref _hookReinstalls);

    /// <summary>
    /// 计划内重装的次数（输入桌面回来 / 系统恢复 / 手动请求）。**不计入 <see cref="HookReinstalls"/>** ——
    /// 它不是"钩子被系统摘除"，而是我们自己按需要做的一次重装（0.1.5 起单列）。
    /// </summary>
    public long HookPlannedReinstalls => Interlocked.Read(ref _hookPlannedReinstalls);
    public long KeyEvents => Interlocked.Read(ref _keyEvents);
    public long Callbacks => Interlocked.Read(ref _callbacks);
    public long TriggersFired => Interlocked.Read(ref _triggersFired);
    public long SwallowedKeys => Interlocked.Read(ref _swallowedKeys);
    public long RawInputEvents => Interlocked.Read(ref _rawInputEvents);
    public long ConfigReloads => Interlocked.Read(ref _configReloads);
    public long PluginLoadFailures => Interlocked.Read(ref _pluginLoadFailures);
    public long SlowCallbacks => Interlocked.Read(ref _slowCallbacks);
    public long StateResets => StateResetsByInvalidation + StateResetsByAppSetSwitch;

    /// <summary>因"输入状态不可信"（钩子重装 / 桌面回来 / 睡眠恢复）清空的次数 —— 这才是异常信号。</summary>
    public long StateResetsByInvalidation => Interlocked.Read(ref _stateResetsByInvalidation);

    /// <summary>因切换应用套清空上一个套按下集合的次数 —— 正常现象。</summary>
    public long StateResetsByAppSetSwitch => Interlocked.Read(ref _stateResetsByAppSetSwitch);

    /// <summary>回放注入失败次数（S7）。非 0 就说明有键可能被卡住过，值得查。</summary>
    public long InjectionFailures => Interlocked.Read(ref _injectionFailures);
    /// <summary>输入宿主报告的错误次数（含钩子安装失败）。</summary>
    public long InputThreadFaults => Interlocked.Read(ref _inputThreadFaults);

    /// <summary>输入线程被重建的次数（S3）。</summary>
    public long InputThreadRebuilds => Interlocked.Read(ref _inputThreadRebuilds);
    public long MatchRejections => Interlocked.Read(ref _matchRejections);
    public long KeyUpsWithoutDown => Interlocked.Read(ref _keyUpsWithoutDown);

    /// <summary>
    /// "Raw Input 比钩子新，但证据不足以判定钩子已死"的次数。
    /// 这是看门狗误判的抑制计数：空闲后第一次按键时，WM_INPUT 可能先于钩子回调被处理，
    /// 旧规则会据此把健康钩子误判为已摘除并重装；现在这类事件只计数、不重装。
    /// </summary>
    public long LivenessRacesIgnored => Interlocked.Read(ref _livenessRacesIgnored);

    /// <summary>
    /// "Raw 领先、事件数也够，但分歧持续得太短（一次突发）"的次数。
    /// 2026-09-23 真机复盘后新增：那 5 次触发全是"回到电脑前的头几个键"，必须在纯策略层拦掉。
    /// </summary>
    public long LivenessBriefIgnored => Interlocked.Read(ref _livenessBriefIgnored);

    /// <summary>
    /// "输入不在我们的桌面上（锁屏 / UAC / 会话切换），因此不做存活判定"的次数。
    /// </summary>
    public long LivenessSessionIgnored => Interlocked.Read(ref _livenessSessionIgnored);

    /// <summary>输入桌面离开过我们这边的次数（锁屏 / UAC / 会话切换）。</summary>
    public long InputDesktopAway => Interlocked.Read(ref _inputDesktopAway);

    /// <summary>输入桌面回来时主动重装钩子的次数（离开够久才算）。</summary>
    public long InputDesktopReturns => Interlocked.Read(ref _inputDesktopReturns);

    /// <summary>输入桌面探测不可用（打不开/取不到名字）的次数（S4）。</summary>
    public long InputDesktopUnknown => Interlocked.Read(ref _inputDesktopUnknown);

    /// <summary>
    /// Raw Input 里那些**永远不会**变成键盘事件的报文数（虚拟键码 0x00/0xFF 的无映射报文）。
    /// 它们只说明"设备在发报文"，不说明"有人按键"，因此不参与存活判定；这里单独计数以便判读。
    /// </summary>
    public long RawEventsWithoutVKey => Interlocked.Read(ref _rawEventsWithoutVKey);

    /// <summary>回调耗时的历史最大值（微秒）。</summary>
    public double MaxCallbackMicros => Interlocked.Read(ref _maxCallbackMicros) / 1000.0;

    public void OnHookInstalled(HookInstallReason reason)
    {
        Interlocked.Increment(ref _hookInstalls);

        switch (reason)
        {
            case HookInstallReason.WatchedDrop:
                Interlocked.Increment(ref _hookReinstalls);
                break;
            case HookInstallReason.Planned:
                Interlocked.Increment(ref _hookPlannedReinstalls);
                break;
        }
    }

    public void OnKeyEvent() => Interlocked.Increment(ref _keyEvents);

    public void OnCallback(double elapsedMicros)
    {
        Interlocked.Increment(ref _callbacks);

        int bucket = 0;
        while (bucket < BucketCount - 1 && elapsedMicros > BucketUpperBoundsMicros[bucket]) bucket++;
        Interlocked.Increment(ref _callbackBuckets[bucket]);

        long value = (long)(elapsedMicros * 1000.0);
        long current = Interlocked.Read(ref _maxCallbackMicros);
        while (value > current)
        {
            long seen = Interlocked.CompareExchange(ref _maxCallbackMicros, value, current);
            if (seen == current) break;
            current = seen;
        }
    }

    /// <summary>直方图快照（各桶计数）。</summary>
    public long[] CallbackBuckets()
    {
        var copy = new long[BucketCount];
        for (int i = 0; i < BucketCount; i++) copy[i] = Interlocked.Read(ref _callbackBuckets[i]);
        return copy;
    }

    /// <summary>各桶的上界（微秒），用于判读。</summary>
    public static IReadOnlyList<double> BucketBounds => BucketUpperBoundsMicros;

    /// <summary>
    /// 由直方图估算分位数：返回"包含该分位数的桶的上界"，属于保守上界（不会低估）。
    /// </summary>
    public static double EstimatePercentileMicros(long[] buckets, double percentile)
    {
        long total = buckets.Sum();
        if (total <= 0) return 0;

        double target = total * percentile;
        long cumulative = 0;
        for (int i = 0; i < buckets.Length; i++)
        {
            cumulative += buckets[i];
            if (cumulative >= target)
            {
                double bound = BucketUpperBoundsMicros[i];
                return double.IsPositiveInfinity(bound) || bound > 1_000_000 ? -1 : bound;
            }
        }

        return -1;
    }

    public void OnSlowCallback() => Interlocked.Increment(ref _slowCallbacks);

    public void OnTriggerFired() => Interlocked.Increment(ref _triggersFired);

    public void OnKeySwallowed() => Interlocked.Increment(ref _swallowedKeys);

    public void OnRawInput() => Interlocked.Increment(ref _rawInputEvents);

    public void OnConfigReloaded() => Interlocked.Increment(ref _configReloads);

    public void OnPluginLoadFailure() => Interlocked.Increment(ref _pluginLoadFailures);

    /// <summary>输入线程因异常被重建的次数（S3）。0.1.5 里一次异常就是"整场没热键"，没有重建这回事。</summary>
    public void OnInputThreadRebuilt() => Interlocked.Increment(ref _inputThreadRebuilds);

    /// <summary>
    /// 输入状态被清空（0.2.0 S6 拆分）。两种来源的语义完全不同，混在一个计数里会让判据失效：
    /// 切套是**正常**的（每次前台变化都可能发生，Alt+Tab 一次就有），
    /// 而"钩子重装 / 桌面回来"才是异常信号。旧字段 <see cref="StateResets"/> 仍等于两者之和。
    /// </summary>
    public void OnStateResetByInvalidation() => Interlocked.Increment(ref _stateResetsByInvalidation);

    /// <summary>切换应用套导致清空上一个套的按下集合（正常现象，不是异常）。</summary>
    public void OnStateResetByAppSetSwitch() => Interlocked.Increment(ref _stateResetsByAppSetSwitch);

    /// <summary>
    /// 回放注入失败的次数（S7）。SendInput 只发出部分事件时会抛（UIPI / 受保护前台 / 安全桌面），
    /// 0.1.5 就那样抛出去，被扣住的键于是永久留在按下状态。
    /// </summary>
    public void OnInjectionFailure() => Interlocked.Increment(ref _injectionFailures);

    public void OnInputThreadFault() => Interlocked.Increment(ref _inputThreadFaults);

    /// <summary>触发键已按下、但严格匹配被额外按键破坏的次数（按键集合被污染的信号）。</summary>
    public void OnMatchRejected() => Interlocked.Increment(ref _matchRejections);

    /// <summary>收到释放事件但该键并不在按下集合里的次数（事件流失去同步的信号）。</summary>
    public void OnKeyUpWithoutDown() => Interlocked.Increment(ref _keyUpsWithoutDown);

    /// <summary>看门狗看到"钩子静默但 Raw 事件太少"，因证据不足而放弃重装的次数。</summary>
    public void OnLivenessRaceIgnored() => Interlocked.Increment(ref _livenessRacesIgnored);

    /// <summary>看门狗看到"Raw 领先、事件够，但分歧只持续了一次突发"，因此不重装的次数。</summary>
    public void OnLivenessBriefIgnored() => Interlocked.Increment(ref _livenessBriefIgnored);

    /// <summary>输入不在我们的桌面上（锁屏/UAC/会话切换），因此不做存活判定的次数。</summary>
    public void OnLivenessSessionIgnored() => Interlocked.Increment(ref _livenessSessionIgnored);

    /// <summary>输入桌面离开我们这边的次数。</summary>
    public void OnInputDesktopAway() => Interlocked.Increment(ref _inputDesktopAway);

    /// <summary>输入桌面回来并主动重装钩子的次数。</summary>
    public void OnInputDesktopReturn() => Interlocked.Increment(ref _inputDesktopReturns);

    /// <summary>
    /// 输入桌面探测不可用（打不开、名字取不到）的次数（S4）。这类拍既不做存活判定也不抑制 ——
    /// 0.1.5 把它当成"不是我们的桌面"，于是钩子真被摘掉时一直抑制、发现不了。
    /// </summary>
    public void OnInputDesktopUnknown() => Interlocked.Increment(ref _inputDesktopUnknown);

    /// <summary>Raw Input 收到无映射键盘报文的次数（钩子不可能看到，不作为存活证据）。</summary>
    public void OnRawEventWithoutVKey() => Interlocked.Increment(ref _rawEventsWithoutVKey);

    public CounterSnapshot Snapshot(TimeSpan uptime, long lastHookEventMs, long lastRawInputMs, long nowMs) => new(
        HookInstalls, HookReinstalls, KeyEvents, Callbacks, TriggersFired, SwallowedKeys,
        RawInputEvents, ConfigReloads, PluginLoadFailures, MaxCallbackMicros, SlowCallbacks,
        StateResets, InputThreadFaults, MatchRejections, KeyUpsWithoutDown, LivenessRacesIgnored, RawEventsWithoutVKey, uptime,
        lastHookEventMs < 0 ? -1 : nowMs - lastHookEventMs,
        lastRawInputMs < 0 ? -1 : nowMs - lastRawInputMs,
        CallbackBuckets(),
        LivenessBriefIgnored, LivenessSessionIgnored, InputDesktopAway, InputDesktopReturns, HookPlannedReinstalls,
        StateResetsByInvalidation, StateResetsByAppSetSwitch, InjectionFailures, InputDesktopUnknown, InputThreadRebuilds);
}

/// <summary>某一时刻的计数快照，用于 write 状态文件与 report 输出。</summary>
public readonly record struct CounterSnapshot(
    long HookInstalls,
    long HookReinstalls,
    long KeyEvents,
    long Callbacks,
    long TriggersFired,
    long SwallowedKeys,
    long RawInputEvents,
    long ConfigReloads,
    long PluginLoadFailures,
    double MaxCallbackMicros,
    long SlowCallbacks,
    long StateResets,
    long InputThreadFaults,
    long MatchRejections,
    long KeyUpsWithoutDown,
    long LivenessRacesIgnored,
    long RawEventsWithoutVKey,
    TimeSpan Uptime,
    long MillisecondsSinceLastHookEvent,
    long MillisecondsSinceLastRawInput,
    long[] CallbackBuckets,
    long LivenessBriefIgnored = 0,
    long LivenessSessionIgnored = 0,
    long InputDesktopAway = 0,
    long InputDesktopReturns = 0,
    long HookPlannedReinstalls = 0,
    long StateResetsByInvalidation = 0,
    long StateResetsByAppSetSwitch = 0,
    long InjectionFailures = 0,
    long InputDesktopUnknown = 0,
    long InputThreadRebuilds = 0);
