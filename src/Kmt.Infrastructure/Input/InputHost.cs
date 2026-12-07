using System.Runtime.InteropServices;
using Kmt.Core.Input;
using Kmt.Core.Keys;
using Kmt.Infrastructure.Diagnostics;
using Kmt.Infrastructure.Interop;

namespace Kmt.Infrastructure.Input;

public sealed record InputHostOptions
{
    /// <summary>看门狗巡检间隔（毫秒）。</summary>
    public int WatchdogIntervalMs { get; init; } = 2000;

    /// <summary>
    /// 判定钩子已死的阈值（毫秒）：Raw Input 的活动比钩子活动新出这么多，
    /// 就认为钩子已被系统静默摘除。
    /// </summary>
    public int HookSilenceThresholdMs { get; init; } = 5000;

    /// <summary>回调耗时超过该值（微秒）就计入慢回调。</summary>
    public int SlowCallbackMicros { get; init; } = 5000;

    /// <summary>是否接受注入按键（压测需要；正常运行时为 false，避免自触发）。</summary>
    public bool AcceptInjectedInput { get; init; }

    /// <summary>是否允许吞键。M1 默认关闭：此时不执行任何动作，吞键只会白白吃掉用户按键。</summary>
    public bool AllowSwallow { get; init; }

    /// <summary>
    /// 记录前 N 个按键事件的原始信息（虚拟键码、扫描码、标志、映射结果）。
    /// 排查"热键为什么按不出来"时，这是唯一能看到钩子上报的原始键码的手段。
    /// 0 表示关闭。
    /// </summary>
    public int TraceKeyCount { get; init; }

    /// <summary>
    /// 记录前 N 个 **Raw Input** 事件的原始信息（VKey、扫描码、标志、消息、设备句柄、ExtraInformation）。
    ///
    /// 与 <see cref="TraceKeyCount"/> 的区别：那个看的是钩子上报的事件，这个看的是 Raw 通道上报的事件。
    /// 当看门狗判定"钩子静默但 Raw 在流动"时，必须能回答"那几个 Raw 事件到底是什么键、来自哪个设备" ——
    /// 否则无法区分"钩子真的被摘掉了"和"Raw 通道被某种钩子看不到的事件污染了"。
    /// 0 表示关闭。
    /// </summary>
    public int LogRawEvents { get; init; }
}

/// <summary>
/// 输入宿主：把低级键盘钩子、Raw Input 存活探测与看门狗**全部放在同一条专用线程**上，
/// 该线程有自己的消息循环与隐藏窗口。
///
/// 为什么这样做（见 docs/adr/0002）：低级钩子跑在安装它的线程上，回调超时会被 Windows
/// 静默摘除且无法感知。因此：
///   - 钩子不再跑在 UI 线程上，界面卡顿不会连累热键；
///   - 回调只做常数级工作，真正的判定由引擎在同一线程内以零分配方式完成；
///   - Raw Input 作为独立信号源，用来发现"钩子已经死了"；
///   - 看门狗在发现钩子静默时自动重装，并通知引擎清空输入状态（避免卡键）。
/// </summary>
public sealed class InputHost : IDisposable
{
    private readonly EngineLog _log;
    private readonly RuntimeCounters _counters;
    private readonly InputHostOptions _options;

    /// <summary>
    /// 时间源（0.2.0 层 0 接缝）：生产环境是 <see cref="MonotonicClockSource"/>，与 0.1.5 的静态调用等价；
    /// 测试里换成可手动推进的假时钟，才能断言"回调某一段花了多久""回放事件排在哪一毫秒"。
    /// </summary>
    private readonly IClock _clock;

    /// <summary>
    /// 注入器（0.2.0 层 0 接缝）：生产环境是 <see cref="SendInputSink"/>；
    /// 测试里换成会抛异常的假注入器，才能覆盖 S7（回放失败不能把键永久留在按下状态）。
    /// </summary>
    private readonly IInputSink _sink;

    /// <summary>
    /// 钩子（0.2.0 层 0 接缝）：生产环境是直连 Win32 的实现；
    /// 测试里换成假钩子，才能覆盖 S1（计划内重装 vs 被系统摘除）、S2（首装失败）、S3（重建）。
    /// </summary>
    private readonly IHotkeyHook _hook;

    private readonly ManualResetEventSlim _ready = new(false);
    private readonly PressedKeys _swallowedDown = new();

    /// <summary>
    /// 刚由我们自己注入的"回放"事件的小环形记录（键 + 是按下还是松开 + 时刻）。
    ///
    /// 为什么需要：注入的事件会**再进一次钩子**。默认情况下它们带着注入标志、会被直接忽略；
    /// 但测试用的 <c>--allow-injected</c> 模式会收下它们 —— 于是回放出来的 win+shift+copilot
    /// 会被当成用户真的按了一次，可能再触发一遍宏。这份记录把那几个事件认出来并跳过。
    /// </summary>
    private const int ReplayEchoCapacity = 64;
    private const int ReplayEchoWindowMs = 1_000;

    /// <summary>待办回放的小环（L1）：只在输入线程上读写，不需要锁。满了就当场注入。</summary>
    private const int PendingReplayCapacity = 8;

    private readonly PendingReplay[] _replayQueue = new PendingReplay[PendingReplayCapacity];
    private int _replayQueueCount;

    private readonly record struct PendingReplay(
        IReadOnlyList<int> MissingDowns,
        IReadOnlyList<int> ReleasedUps);
    private readonly int[] _replayEchoKey = new int[ReplayEchoCapacity];
    private readonly int[] _replayEchoKind = new int[ReplayEchoCapacity];   // 0 空 / 1 按下 / 2 松开
    private readonly long[] _replayEchoMs = new long[ReplayEchoCapacity];
    private int _replayEchoCursor;

    private Thread? _thread;
    private IntPtr _hwnd = IntPtr.Zero;
    private NativeMethods.WndProcDelegate? _wndProc;   // 必须持有强引用，否则会被 GC 回收
    private ushort _classAtom;

    /// <summary>
    /// 本实例当前的窗口类名。0.1.5 用固定名字，于是同一进程里第二个 <see cref="InputHost"/>
    /// 会因"类已存在"而注册失败 —— 这既是 S2 用例无法构造的原因，也是 S3（输入线程异常后重建）
    /// 必须绕开的障碍：重建时换一个新类名即可，不再需要先注销旧类。
    /// </summary>
    private string _className = NextWindowClassName();

    private static int _instanceSequence;

    /// <summary>重建限频窗口（S3）：30 秒内最多 3 次。</summary>
    private const long RebuildWindowMs = 30_000;
    private const int MaxRebuildsPerWindow = 3;

    /// <summary>异常后等多久再重建（S3）：留一拍给清理与状态回写。</summary>
    private const int RebuildDelayMs = 500;

    private long _rebuildWindowStartMs;
    private int _rebuildAttemptsInWindow;
    private int _rebuildSuppressed;
    private volatile bool _stopping;

    private long _lastHookEventMs = -1;
    private int _tracedKeys;

    /// <summary>
    /// 自钩子最后一次事件以来收到的 Raw Input 事件数。
    /// 用来避免**把健康的钩子误判为已死**：同一次击键里，WM_INPUT 有可能先于钩子回调被处理，
    /// 于是"最后一次 Raw 比最后一次钩子新"在长时间空闲后的第一次按键上必然成立 —— 但那只说明
    /// 一次事件，不说明钩子失明。只有当 Raw 事件流在钩子静默之后仍持续、且累积到足够多事件时，
    /// 才能判定钩子真的没在收事件。
    /// </summary>
    private int _rawEventsSinceHook;
    private int _livenessRaceLogs;

    /// <summary>
    /// 第一个"计数事件"（钩子静默窗口打开之后收到的第一个 Raw 事件）的时刻；-1 表示窗口未打开。
    ///
    /// 为什么需要它：真机 5 次误判的形状都是"安静期之后回到电脑前的头几个键"——3 个事件在 200–500 ms
    /// 内到达，看门狗在第 3 个上就重装了。判定现在要求**分歧持续**一段时间（见
    /// <see cref="ChannelLiveness.MinimumDivergenceSpanMs"/>），这个时间戳就是那段"持续"的起点：
    /// 只在窗口打开后的第一个事件上写一次，钩子收到事件或钩子重装时清零。
    /// </summary>
    private long _firstRawEventSinceHookMs = -1;

    private int _livenessBriefLogs;
    private int _livenessSessionLogs;
    private int _livenessUnknownLogs;

    /// <summary>
    /// 输入桌面探测的缓存时长（毫秒）：热路径上不做内核往返，最多这么久探一次。
    /// 桌面探测只在输入线程上调用（见 <see cref="CheckHookLiveness"/>）。
    /// </summary>
    private const int DesktopProbeTtlMs = 500;

    private long _lastDesktopProbeMs = -1;
    private InputDesktopState _lastDesktopProbeState = InputDesktopState.Ours;
    private string _desktopDescription = "(尚未探测)";

    /// <summary>输入桌面离开我们这边的时刻；-1 表示一直在我们这边。</summary>
    private long _inputDesktopAwaySinceMs = -1;

    /// <summary>每次运行最多写多少条"误判抑制"日志：这是正常现象，不该刷爆日志。</summary>
    private const int MaxLivenessRaceLogs = 20;

    private long _lastRawInputMs = -1;
    private long _hookInstalledAtMs = -1;

    /// <summary>是否曾经成功安装过钩子（S2：首装失败后的重试不算"被系统摘除后自愈"）。</summary>
    private volatile bool _everInstalled;

    /// <summary>本次启动的首次安装失败了（S2：让 Start() 如实返回失败）。</summary>
    private volatile bool _startupHookFailed;
    private string? _lastError;
    private string _reinstallReason = "";

    /// <param name="log">引擎日志。</param>
    /// <param name="counters">运行时计数。</param>
    /// <param name="options">输入宿主选项。</param>
    /// <param name="clock">
    /// 时间源接缝；传 <c>null</c> 用 <see cref="MonotonicClockSource.Instance"/>（与 0.1.5 行为一致）。
    /// 生产代码一律不传，只有接缝用例会传假时钟。
    /// </param>
    /// <param name="sink">
    /// 注入器接缝；传 <c>null</c> 用 <see cref="SendInputSink.Instance"/>（与 0.1.5 行为一致）。
    /// 生产代码一律不传，只有接缝用例会传假注入器。
    /// </param>
    /// <param name="hook">
    /// 钩子接缝；传 <c>null</c> 用直连 Win32 的实现（与 0.1.5 行为一致）。
    /// 生产代码一律不传，只有接缝用例会传假钩子。
    /// </param>
    public InputHost(
        EngineLog log,
        RuntimeCounters counters,
        InputHostOptions? options = null,
        IClock? clock = null,
        IInputSink? sink = null,
        IHotkeyHook? hook = null)
    {
        _log = log;
        _counters = counters;
        _options = options ?? new InputHostOptions();
        _clock = clock ?? MonotonicClockSource.Instance;
        _sink = sink ?? SendInputSink.Instance;
        _hook = hook ?? new Win32HotkeyHook();
    }

    /// <summary>
    /// 按键事件回调：(虚拟键码, 是否按下, 分段时刻) → 是否要求吞掉该键。
    /// 在输入线程上同步调用，必须快；<paramref name="segments"/> 用 <c>ref</c> 传，
    /// 回调方（引擎）在同一帧里把判定/入队/回放的时刻填进去，不产生分配。
    /// </summary>
    public KeyEventCallback? KeyEventHandler { get; set; }

    /// <summary>
    /// 钩子被（重新）安装时触发。参数是（人类可读原因, 安装原因分类）——
    /// 分类必须交给接收方：只靠文案比对会把"计划内重装"当成"被系统摘除后自愈"（S1）。
    /// </summary>
    public event Action<string, HookInstallReason>? HookInstalled;

    /// <summary>输入状态不可信（重装、睡眠恢复）时触发，接收方应清空按下集合与顺序进度。</summary>
    public event Action<string>? InputStateInvalidated;

    /// <summary>
    /// 系统即将关机/注销时触发（WM_QUERYENDSESSION / WM_ENDSESSION）。
    /// 接收方应在主线程上执行优雅停止 —— 否则每次重启都会留下一场"未正常结束"的会话，
    /// 那段累计挂机时长也就丢了。
    /// 注意：本事件在线程池线程上触发，接收方不得在输入线程上同步执行停止流程（会自我等待）。
    /// </summary>
    public event Action<string>? SystemShutdownRequested;

    /// <summary>
    /// 回调耗时超过阈值时触发（0.2.0 起带分段时刻与 GC 次数）。非热路径：只在真的慢了才走一次，
    /// 用于把"慢回调"变成 IPC 事件流里的一等事件（M2-IPC 的 <c>slow_callback</c>）。
    /// </summary>
    public event Action<SlowCallbackInfo>? SlowCallback;

    public bool IsHookInstalled => _hook.IsInstalled;

    public long LastHookEventMs => Interlocked.Read(ref _lastHookEventMs);

    public long LastRawInputMs => Interlocked.Read(ref _lastRawInputMs);

    public string? LastError => _lastError;

    public bool AcceptInjectedInput => _options.AcceptInjectedInput;

    public bool AllowSwallow => _options.AllowSwallow;

    /// <summary>
    /// 把 leader 延迟窗口扣住的按键**还给系统**（两趟：先补缺的按下，再补已松开的释放）。
    ///
    /// 由引擎在钩子回调里同步调用（同一条输入线程），注入的事件排在当前事件之后处理。
    /// 对"注入过按下、但物理上还按着"的键，这里会**撤销成对吞键记录** —— 否则用户松手时
    /// 那个 up 会被吞掉，系统就永远停在"按下"状态（修饰键卡住）。
    /// </summary>
    public void ReplayKeys(IReadOnlyList<int> missingDowns, IReadOnlyList<int> releasedUps)
    {
        foreach (int virtualKey in missingDowns)
        {
            _swallowedDown.Remove(virtualKey);
            NoteReplayEcho(virtualKey, isDown: true);
            TryInject(() => _sink.KeyDown(virtualKey));
        }

        // S7（0.2.0）：释放这一趟**必须无条件跑完**。
        // 0.1.5 的写法是两趟都裸调用：SendInput 只发出部分事件时会抛（UIPI / 受保护前台 /
        // 安全桌面都会），于是"前面按下已经注入、后面的松开再也没执行" —— 那个键就永久卡在
        // 按下状态。现在每次注入单独兜住，失败只记计数与最后错误，绝不向外抛。
        foreach (int virtualKey in releasedUps)
        {
            NoteReplayEcho(virtualKey, isDown: false);
            TryInject(() => _sink.KeyUp(virtualKey));
        }
    }

    /// <summary>
    /// 把一次回放排进输入线程的待办（L1，0.2.0）。
    ///
    /// 为什么不能在钩子回调里直接注入：<c>SendInput</c> 是一次内核往返，注入的事件还要再走一遍
    /// 钩子链 —— 实测贴着 leader 回放的那两次慢回调是 11.8 / 12.2 毫秒，历史最高 426 毫秒。
    /// 这里只把两个数组的引用塞进预分配小环、PostMessage 一个 WM_APP；注入发生在**当前回调返回之后**
    /// 的下一条消息里。顺序不受影响：注入事件本来就会被排在当前事件之后处理。
    ///
    /// 只在输入线程上调用（钩子回调里），因此环不需要锁。
    /// </summary>
    public void QueueReplay(IReadOnlyList<int> missingDowns, IReadOnlyList<int> releasedUps)
    {
        if (missingDowns.Count == 0 && releasedUps.Count == 0) return;

        // 环满（极端情况：连续多次回放且消息循环没跟上）：宁可当场注入，也不能把键丢掉。
        if (_replayQueueCount >= PendingReplayCapacity)
        {
            ReplayKeys(missingDowns, releasedUps);
            return;
        }

        bool wasEmpty = _replayQueueCount == 0;
        _replayQueue[_replayQueueCount++] = new PendingReplay(missingDowns, releasedUps);

        if (!wasEmpty) return;

        if (_hwnd == IntPtr.Zero)
        {
            // 窗口还没建好（理论上不会发生）：当场做完，别把键留住。
            DrainPendingReplays();
            return;
        }

        NativeMethods.PostMessageW(_hwnd, NativeMethods.WmAppReplayKeys, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>把待办回放全部做完（在输入线程的消息循环里调用，已不在钩子回调内）。</summary>
    private void DrainPendingReplays()
    {
        int count = _replayQueueCount;
        _replayQueueCount = 0;

        for (int i = 0; i < count; i++)
        {
            PendingReplay pending = _replayQueue[i];
            _replayQueue[i] = default;

            ReplayKeys(pending.MissingDowns, pending.ReleasedUps);
        }
    }
    /// <summary>
    /// 一次注入的最外层兜底（S7）。**不给回调抛异常**：这里跑在钩子线程上，
    /// 抛出会被外层 catch 记成"输入线程异常"，反而掩盖真正的问题。
    /// </summary>
    private void TryInject(Action inject)
    {
        try
        {
            inject();
        }
        catch (Exception ex)
        {
            _counters.OnInjectionFailure();

            // 不在这里写日志（回调里不写日志，见 HookCallback 的说明）；只留最后错误，
            // 由 status.json 的 lastError 字段带出去。
            _lastError = "回放注入失败：" + ex.Message;
        }
    }

    private void NoteReplayEcho(int virtualKey, bool isDown)
    {
        int slot = _replayEchoCursor++ & (ReplayEchoCapacity - 1);
        _replayEchoKey[slot] = virtualKey;
        _replayEchoKind[slot] = isDown ? 1 : 2;
        _replayEchoMs[slot] = _clock.NowMs;
    }

    /// <summary>这个注入事件是不是我们自己刚回放出去的？是则消费掉记录并返回 true。</summary>
    private bool ConsumeReplayEcho(int virtualKey, bool isDown)
    {
        long now = _clock.NowMs;
        int wanted = isDown ? 1 : 2;

        for (int i = 0; i < ReplayEchoCapacity; i++)
        {
            if (_replayEchoKind[i] != wanted || _replayEchoKey[i] != virtualKey) continue;
            if (now - _replayEchoMs[i] > ReplayEchoWindowMs) continue;

            _replayEchoKind[i] = 0;
            return true;
        }

        return false;
    }

    /// <summary>启动输入线程并等待钩子就绪。</summary>
    public bool Start(TimeSpan? timeout = null)
    {
        _stopping = false;
        _startupHookFailed = false;
        _ready.Reset();

        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "kmt-input",
        };
        _thread.Start();

        bool ready = _ready.Wait(timeout ?? TimeSpan.FromSeconds(5));

        // S2：首装失败不再装作成功 —— 否则调用方会以"钩子在装"的假设继续跑一整场。
        return ready && !_startupHookFailed;
    }

    /// <summary>
    /// 把关机请求转交出去：必须异步，接收方会执行包含"等待输入线程退出"的停止流程，
    /// 若在输入线程上同步调用就会自我等待。
    /// </summary>
    private void RaiseShutdownRequested(string reason)
    {
        var handler = SystemShutdownRequested;
        if (handler is null) return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                handler(reason);
            }
            catch (Exception ex)
            {
                _log.Error("处理关机请求失败", ex);
            }
        });
    }

    /// <summary>请求在输入线程上重装钩子（线程安全）。</summary>
    public void RequestReinstall(string reason)    {
        _reinstallReason = reason;
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.PostMessageW(_hwnd, NativeMethods.WmAppReinstallHook, IntPtr.Zero, IntPtr.Zero);
        }
    }

    /// <summary>
    /// 仅用于验收：主动卸载钩子且**不重装**，从而复现"钩子被系统静默摘除"的状态，
    /// 用来验证看门狗能否发现并自愈。正常运行路径绝不会调用它（只能由显式命令行开关触发）。
    /// </summary>
    public bool SimulateHookDrop()
    {
        if (_hwnd == IntPtr.Zero) return false;
        return NativeMethods.PostMessageW(_hwnd, NativeMethods.WmAppSimulateHookDrop, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// 仅用于验收：让输入线程抛一次异常，用来验证 S3（异常后由线程池重建，钩子与看门狗一起回来）。
    /// 正常运行路径绝不会触发它。
    /// </summary>
    public bool SimulateThreadFault()
    {
        if (_hwnd == IntPtr.Zero) return false;
        return NativeMethods.PostMessageW(_hwnd, NativeMethods.WmAppSimulateThreadFault, IntPtr.Zero, IntPtr.Zero);
    }

    private void DropHookForTest()
    {
        if (_hook.IsInstalled)
        {
            _hook.Uninstall();
            _swallowedDown.Clear();
        }

        _log.Warn("测试模式：已主动卸载钩子且不重装 —— 现在应当由看门狗发现并恢复");
    }

    private void ThreadMain()
    {
        try
        {
            _wndProc = WindowProc;

            var wndClass = new NativeMethods.WndClassEx
            {
                CbSize = (uint)Marshal.SizeOf<NativeMethods.WndClassEx>(),
                Style = 0,
                LpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                HInstance = NativeMethods.GetModuleHandleW(null),
                LpszClassName = _className,
            };

            _classAtom = NativeMethods.RegisterClassExW(ref wndClass);
            if (_classAtom == 0)
            {
                _lastError = "RegisterClassEx 失败，Win32 错误码 " + Marshal.GetLastWin32Error();
                _log.Error(_lastError);
                _startupHookFailed = true;   // S2：输入宿主没起来，Start() 必须如实返回失败
                _ready.Set();
                return;
            }

            // 隐藏的顶层窗口（不是 message-only）：Raw Input 与电源广播都需要真实窗口。
            _hwnd = NativeMethods.CreateWindowExW(
                0, wndClass.LpszClassName, "KmtInputHost", 0x80000000 /* WS_POPUP */,
                0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wndClass.HInstance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                _lastError = "CreateWindowEx 失败，Win32 错误码 " + Marshal.GetLastWin32Error();
                _log.Error(_lastError);
                _startupHookFailed = true;
                _ready.Set();
                return;
            }

            RegisterRawInput();
            InstallHook("启动", HookInstallReason.Startup);

            // 输入桌面自检：把"当前输入落在哪个桌面、是不是远程会话"写进日志（一行）。
            // 为什么在启动时就写：桌面探测是判定"钩子是否真的失明"的前提（锁屏/UAC/会话切换期间
            // 输入本来就不会送给我们的钩子），探测本身出问题（打不开、名字取不到）必须能在真机日志里
            // 一眼看到，而不是等某次判定出错才发现。顺带把探测缓存预热上。
            ProbeDesktop(_clock.NowMs);
            _log.Event("INPUT_DESKTOP",
                $"输入桌面={_desktopDescription}；会话={(InputDesktopProbe.IsRemoteSession() ? "远程" : "本地")}；" +
                "锁屏/UAC/会话切换期间不做存活判定，回到本桌面时主动重装钩子");

            NativeMethods.SetTimer(_hwnd, new IntPtr(1), (uint)_options.WatchdogIntervalMs, IntPtr.Zero);

            _ready.Set();

            while (NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessageW(ref msg);
                if (_stopping) break;
            }
        }
        catch (Exception ex)
        {
            _lastError = "输入线程异常：" + ex.Message;
            _counters.OnInputThreadFault();
            _log.Error("输入线程异常", ex);
            _ready.Set();

            // S3（0.2.0）：0.1.5 在这里直接让线程结束 —— 看门狗是同一条线程上的 WM_TIMER，
            // 跟着一起消失，而且窗口类名固定导致 Start() 再也起不来。结果是一次异常 =
            // 整场会话没有热键。现在改成"置重建请求"，由线程池延时重建。
            if (!_stopping) ScheduleRebuild(_lastError);
        }
        finally
        {
            Cleanup();
        }
    }

    /// <summary>
    /// 安排一次输入线程重建（S3）。限频：30 秒窗口内最多 3 次，避免"异常可复现"时变成重装风暴。
    /// </summary>
    private void ScheduleRebuild(string reason)
    {
        long now = _clock.NowMs;
        if (now - _rebuildWindowStartMs > RebuildWindowMs)
        {
            _rebuildWindowStartMs = now;
            _rebuildAttemptsInWindow = 0;
        }

        if (++_rebuildAttemptsInWindow > MaxRebuildsPerWindow)
        {
            if (Interlocked.Increment(ref _rebuildSuppressed) == 1)
            {
                _log.Error($"输入线程重建已达上限（{RebuildWindowMs / 1000} 秒内 {MaxRebuildsPerWindow} 次）：不再重建。" +
                           "本次运行的热键可能已失效，请重启引擎");
            }

            return;
        }

        _log.Warn($"输入线程需要重建（{reason}）：{RebuildDelayMs} ms 后重试，第 {_rebuildAttemptsInWindow} 次");

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(RebuildDelayMs);
            if (_stopping) return;

            _counters.OnInputThreadRebuilt();

            // 输入状态一定不可信：清空吞键记录并通知引擎清掉按下集合与延迟窗口，
            // 否则重建前后各按着一半的键会变成卡键。
            _swallowedDown.Clear();
            InputStateInvalidated?.Invoke("输入线程异常后重建");

            // 窗口类名必须换新的：类一旦注册就无法在同一进程里重复注册（0.1.5 正是卡在这儿）。
            _className = NextWindowClassName();
            _hwnd = IntPtr.Zero;
            _classAtom = 0;
            _ready.Reset();
            _startupHookFailed = false;

            _thread = new Thread(ThreadMain)
            {
                IsBackground = true,
                Name = "kmt-input-rebuild",
            };
            _thread.Start();

            bool ok = _ready.Wait(TimeSpan.FromSeconds(5)) && !_startupHookFailed;
            if (ok)
            {
                _log.Event("INPUT_THREAD_REBUILT", "输入线程已重建：钩子重新安装，输入状态已清空");
            }
            else
            {
                _log.Error("输入线程重建失败：" + (_lastError ?? "未知原因"));
            }
        });
    }

    private static string NextWindowClassName() =>
        "KmtInputHostWindow." + Environment.ProcessId + "." + Interlocked.Increment(ref _instanceSequence);

    private void RegisterRawInput()
    {
        var devices = new[]
        {
            new NativeMethods.RawInputDevice
            {
                UsagePage = NativeMethods.HidUsagePageGeneric,
                Usage = NativeMethods.HidUsageKeyboard,
                Flags = NativeMethods.RidevInputSink,
                Target = _hwnd,
            },
        };

        if (!NativeMethods.RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<NativeMethods.RawInputDevice>()))
        {
            // 退化为"没有存活探测"：钩子本身仍可用，但失去自愈能力，必须记录清楚。
            _log.Warn("注册 Raw Input 失败（Win32 错误码 " + Marshal.GetLastWin32Error() + "），本次运行将失去钩子存活探测能力");
        }
    }

    private void InstallHook(string reason, HookInstallReason kind)
    {
        int installError = _hook.Install(HookCallback);

        _swallowedDown.Clear();

        if (installError != 0)
        {
            _lastError = "安装键盘钩子失败，Win32 错误码 " + installError;
            _counters.OnInputThreadFault();
            _log.Error(_lastError);

            // S2（0.2.0）：首装失败必须让 Start() 知道。0.1.5 只记日志、线程照常跑消息循环，
            // 于是"装不上钩子"变成一个静默状态（Start 仍返回 true），5 秒后才被看门狗当成"自愈"。
            if (!_everInstalled) _startupHookFailed = true;
            return;
        }

        // S2：时间基准只在**装成功之后**写。0.1.5 先写基准再判成败，于是"首装失败、随后重试成功"
        // 会被看门狗记成"被系统摘除后自愈" —— hookReinstalls 这个判据就假了。
        bool wasEverInstalled = _everInstalled;
        long now = _clock.NowMs;
        _hookInstalledAtMs = now;
        _everInstalled = true;

        // 从未成功过时的重试按"启动"口径记账，并单独落一条 HOOK_INSTALL_RETRIED。
        bool retriedStartup = !wasEverInstalled && kind == HookInstallReason.WatchedDrop;
        HookInstallReason effectiveKind = retriedStartup ? HookInstallReason.Startup : kind;

        // 安装成功的瞬间作为"钩子存活"的基准。若沿用旧时间戳，重装后拿它跟新到达的 Raw Input 事件比较，
        // 会立刻再次判定"钩子已死"，形成连环重装。
        Interlocked.Exchange(ref _lastHookEventMs, now);
        Interlocked.Exchange(ref _lastRawInputMs, now);
        Interlocked.Exchange(ref _rawEventsSinceHook, 0);
        Interlocked.Exchange(ref _firstRawEventSinceHookMs, -1);

        _counters.OnHookInstalled(effectiveKind);

        // 日志分类按"原因"分开：HOOK_INSTALLED（启动）/ HOOK_REINSTALLED（被系统摘除后自愈）/
        // HOOK_REINSTALLED_PLANNED（计划内：桌面回来、系统恢复、手动请求）/
        // HOOK_INSTALL_RETRIED（首装失败后的重试，S2）。
        // 分开的理由与计数一致：M1 的判读口径是"HOOK_REINSTALLED 应为 0"，
        // 计划内重装混进来的话这条口径就失效了（0.1.5 修）。
        string category = retriedStartup
            ? "HOOK_INSTALL_RETRIED"
            : effectiveKind switch
            {
                HookInstallReason.Startup => "HOOK_INSTALLED",
                HookInstallReason.WatchedDrop => "HOOK_REINSTALLED",
                _ => "HOOK_REINSTALLED_PLANNED",
            };
        _log.Event(category, reason);

        // 重装后输入状态不可信，必须通知引擎清空，否则会遗留"卡住的按键"。
        InputStateInvalidated?.Invoke(reason);

        // S1（0.2.0）：把安装原因一起交出去 —— 只有"被系统摘除后自愈"才该算恢复，
        // 0.1.5 靠中文文案比对（reason == "启动"），于是计划内重装全被当成恢复（约 300 次误报）。
        HookInstalled?.Invoke(reason, effectiveKind);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return _hook.CallNext(nCode, wParam, lParam);

        long startTicks = _clock.RawTicks;
        bool swallow = false;

        // A2：分段时刻。整个结构在栈上，通过 ref 传给引擎、随慢回调事件按值带走，不产生分配。
        var segments = default(CallbackSegments);
        segments.Entry = startTicks;

        try
        {
            int message = wParam.ToInt32();
            bool down = message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown;
            bool up = message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp;

            if (down || up)
            {
                var data = Marshal.PtrToStructure<NativeMethods.KbdLlHookStruct>(lParam);

                // L5：这一次回调只取一次墙钟/单调时刻，往下传给引擎（0.1.5 各取各的，能取 2–3 次）。
                long nowMs = _clock.NowMs;
                segments.NowMs = nowMs;

                Interlocked.Exchange(ref _lastHookEventMs, nowMs);
                Interlocked.Exchange(ref _rawEventsSinceHook, 0);   // 钩子刚证明自己是活的
                Interlocked.Exchange(ref _firstRawEventSinceHookMs, -1);
                _counters.OnKeyEvent();

                bool injected = HookKeyMapper.IsInjected(data.Flags);
                if (!injected || _options.AcceptInjectedInput)
                {
                    int virtualKey = HookKeyMapper.FromRaw((int)data.VkCode, data.ScanCode, data.Flags);
                    segments.Mapped = _clock.RawTicks;

                    // 我们自己刚回放出去的事件（只有 --allow-injected 模式会走到这里）：不要当成真实输入。
                    if (injected && ConsumeReplayEcho(virtualKey, down)) return IntPtr.Zero;

                    if (_options.TraceKeyCount > 0 && _tracedKeys < _options.TraceKeyCount)
                    {
                        _tracedKeys++;
                        _log.Event("KEY_TRACE",
                            $"down={down} 原始vk=0x{data.VkCode:X2} scan=0x{data.ScanCode:X2} flags=0x{data.Flags:X2} " +
                            $"注入={injected} 映射后={KeyCatalog.Format(virtualKey)}(0x{virtualKey:X2})");
                    }

                    if (down)
                    {
                        bool requested = KeyEventHandler?.Invoke(virtualKey, true, ref segments) ?? false;
                        if (requested && _options.AllowSwallow)
                        {
                            _swallowedDown.Add(virtualKey);
                            _counters.OnKeySwallowed();
                            swallow = true;
                        }
                    }
                    else
                    {
                        // 成对吞键：只有本工具吞过按下事件的键，才吞掉它的释放事件。
                        bool wasSwallowed = _swallowedDown.Remove(virtualKey);
                        bool requested = KeyEventHandler?.Invoke(virtualKey, false, ref segments) ?? false;
                        if (wasSwallowed || (requested && _options.AllowSwallow))
                        {
                            if (requested && _options.AllowSwallow) _counters.OnKeySwallowed();
                            swallow = true;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // 钩子里绝不能让异常逃逸：宁可放行按键，也不能让输入卡住。
            _counters.OnInputThreadFault();
            _log.Error("钩子回调异常", ex);
            swallow = false;
        }
        finally
        {
            double micros = _clock.TicksToMicroseconds(_clock.RawTicks - startTicks);
            _counters.OnCallback(micros);
            if (micros > _options.SlowCallbackMicros)
            {
                _counters.OnSlowCallback();

                // **慢回调这条路径绝不写日志**：文件 IO（日志锁 + 缓冲写满时的真实落盘）实测把这条回调顶到
                // 10271 微秒（2026-09-17 19:43 真机日志），而低级钩子只有几百毫秒的容忍度。
                // 只发事件、只加计数；日志由订阅方在非钩子线程上写（见 EngineHost.OnSlowCallback）。
                // 说明（0.2.0 M2）：回调里唯一允许落日志的是显式开启的 --trace-keys 追踪和 catch 里那句
                // 异常记录 —— 前者是使用者主动打开的诊断开关（且有条数预算），后者是"已经出事了"。

                // 通知订阅者（IPC 事件流）。这里已经不是热路径的常规分支：只在真慢了才走一次，
                // 且订阅方只做入队，不做序列化与 IO。
                // A2：带上分段时刻与当时的 GC 次数 —— 没有它们，"426 ms 是哪一段"永远只能猜。
                var info = new SlowCallbackInfo(
                    micros,
                    _options.SlowCallbackMicros,
                    segments,
                    GC.CollectionCount(0),
                    GC.CollectionCount(1),
                    GC.CollectionCount(2));

                try { SlowCallback?.Invoke(info); } catch { /* 事件订阅者出错不能影响钩子 */ }
            }
        }

        return swallow ? new IntPtr(1) : _hook.CallNext(nCode, wParam, lParam);
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WmInput:
                OnRawInput(lParam);
                return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);

            case NativeMethods.WmTimer:
                RunWatchdog();
                return IntPtr.Zero;

            case NativeMethods.WmAppReinstallHook:
                InstallHook(string.IsNullOrEmpty(_reinstallReason) ? "手动请求" : _reinstallReason, HookInstallReason.Planned);
                return IntPtr.Zero;

            case NativeMethods.WmAppSimulateHookDrop:
                DropHookForTest();
                return IntPtr.Zero;

            case NativeMethods.WmAppSimulateThreadFault:
                // S3 的验收入口：在消息循环里抛一次，ThreadMain 的 catch 会走"重建"路径。
                // 与 SimulateHookDrop 一样，只由显式调用触发，正常运行路径永远不会下发这条消息。
                throw new InvalidOperationException("验收测试：模拟输入线程异常（S3）");

            case NativeMethods.WmAppReplayKeys:
                // L1：回放待办在这里执行 —— 已经不在钩子回调里了，SendInput 的内核往返不占回调时间。
                DrainPendingReplays();
                return IntPtr.Zero;

            case NativeMethods.WmPowerBroadcast:
                int reason = wParam.ToInt32();
                if (reason is NativeMethods.PbtApmResumeAutomatic or NativeMethods.PbtApmResumeSuspend)
                {
                    _log.Event("SYSTEM_RESUME", "检测到系统从睡眠/休眠恢复，重装钩子并清空输入状态");
                    InstallHook("系统恢复", HookInstallReason.Planned);
                }
                return IntPtr.Zero;

            case 0x0011: // WM_QUERYENDSESSION：返回 TRUE 允许关机，并请主线程准备优雅停止
            case 0x0016: // WM_ENDSESSION
                _log.Event("SYSTEM_SHUTDOWN", msg == 0x0011 ? "系统询问是否可以关机，已允许" : "系统正在关机/注销");
                RaiseShutdownRequested(msg == 0x0011 ? "系统关机（查询阶段）" : "系统关机");
                return new IntPtr(1);

            case NativeMethods.WmClose:
                NativeMethods.DestroyWindow(hWnd);
                return IntPtr.Zero;

            case NativeMethods.WmDestroy:
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    /// <summary>
    /// Raw Input 解码缓冲（R2，0.2.0）。只在输入线程上分配与释放 —— 0.1.5 每个 WM_INPUT
    /// 都要 AllocHGlobal/FreeHGlobal 一次，那是和钩子回调同一条线程上的非托管堆往返。
    /// </summary>
    private IntPtr _rawInputBuffer;

    private const int RawInputBufferSize = 64;

    private void OnRawInput(IntPtr hRawInput)
    {
        try
        {
            // R2（0.2.0）：缓冲提升为实例字段。0.1.5 每个 WM_INPUT 都 AllocHGlobal/FreeHGlobal 一次，
            // 而这条路径和钩子回调跑在同一条线程上（非托管堆往返会直接算进按键延迟）。
            if (_rawInputBuffer == IntPtr.Zero)
            {
                _rawInputBuffer = Marshal.AllocHGlobal(RawInputBufferSize);
            }

            uint size = RawInputBufferSize;
            IntPtr buffer = _rawInputBuffer;
            {
                uint written = NativeMethods.GetRawInputData(
                    hRawInput,
                    NativeMethods.RidInput,
                    buffer,
                    ref size,
                    (uint)Marshal.SizeOf<NativeMethods.RawInputHeader>());

                if (written == uint.MaxValue) return;

                var header = Marshal.PtrToStructure<NativeMethods.RawInputHeader>(buffer);
                if (header.Type != NativeMethods.RimTypeKeyboard) return;

                // 记下这个事件的身份：一旦判定"钩子静默"，日志里必须能回答"那几个 Raw 事件到底是什么键"。
                // 只读一次结构体、写进预分配的环形缓冲，不做分配也不做 IO。
                var key = Marshal.PtrToStructure<NativeMethods.RawKeyboard>(
                    buffer + Marshal.SizeOf<NativeMethods.RawInputHeader>());

                long now = _clock.NowMs;
                RecordRawEvent(now, key, header.Device);

                if (_options.LogRawEvents > 0 && Interlocked.Increment(ref _loggedRawEvents) <= _options.LogRawEvents)
                {
                    _log.Event("RAW_TRACE",
                        $"vk=0x{key.VKey:X2}({KeyCatalog.Format(key.VKey)}) scan=0x{key.MakeCode:X2} " +
                        $"flags=0x{key.Flags:X2} msg=0x{key.Message:X4} extra=0x{key.ExtraInformation:X8} " +
                        $"dev=0x{header.Device.ToInt64():X} 距上次钩子事件 {AgeOfHookEvent(now)} ms");
                }

                _counters.OnRawInput();

                // 关键一：Raw Input 里有一部分事件**永远不会**变成键盘事件（虚拟键码 0x00/0xFF 的无映射报文，
                // 例如虚拟键盘/远控驱动发来的报文）。统计上照记，但绝不拿它当"输入在流动"的证据 ——
                // 否则用户停手 5 秒后就会被判成"钩子已死"。实测这类报文以约 27/秒持续到来。
                if (!ChannelLiveness.CanReachHook(key.VKey))
                {
                    _counters.OnRawEventWithoutVKey();
                    if (_options.LogRawEvents > 0 && _suppressedRawWithoutVKeyLogs < MaxRawWithoutVKeyLogs)
                    {
                        _suppressedRawWithoutVKeyLogs++;
                        _log.Event("RAW_WITHOUT_VKEY",
                            $"Raw Input 收到无映射键盘报文（vk=0x{key.VKey:X2} scan=0x{key.MakeCode:X2} " +
                            $"flags=0x{key.Flags:X2} msg=0x{key.Message:X4}）：钩子不可能看到它，不计入存活判定");
                    }
                    return;
                }

                Interlocked.Exchange(ref _lastRawInputMs, now);

                // 关键二：计数的语义是"钩子已经静默超过阈值**之后**又来了几个 Raw 事件"。
                // 若按"自钩子最后一次事件以来"计数，钩子静默的头 5 秒里到达的事件会先把计数充到 3，
                // 之后任何一个按键都会把它顶过阈值 —— 实测就是这样连环误判的（16:12–16:17 连续 8 次）。
                // 所以窗口没打开时把计数清零，只有窗口打开后才累加。
                long reference = Interlocked.Read(ref _lastHookEventMs);
                if (reference < 0) reference = _hookInstalledAtMs;
                bool windowOpen = reference >= 0 && now - reference > _options.HookSilenceThresholdMs;
                if (windowOpen)
                {
                    // 第一个计数事件就是"分歧起点"：只写一次，之后不再动（重置在钩子收到事件或重装时）。
                    if (Interlocked.Increment(ref _rawEventsSinceHook) == 1)
                    {
                        Interlocked.Exchange(ref _firstRawEventSinceHookMs, now);
                    }
                }
                else
                {
                    Interlocked.Exchange(ref _rawEventsSinceHook, 0);
                    Interlocked.Exchange(ref _firstRawEventSinceHookMs, -1);
                }

                // 关键三：每个 Raw Input 事件到达时立刻做一次存活判定。
                // 只靠 2 秒定时器的话，钩子失效后到达的"第一个事件"会被漏掉；而且如果期间无人按键，
                // 看门狗根本没有可比对的信号 —— 这正是卡键恢复场景一开始测不过的原因。
                CheckHookLiveness();
            }
        }
        catch (Exception ex)
        {
            _counters.OnInputThreadFault();
            _log.Error("处理 Raw Input 失败", ex);
        }
    }

    /// <summary>最近若干 Raw 事件的身份（环形缓冲，预分配：输入线程上不允许分配内存）。</summary>
    private readonly struct RawEvent(long atMs, int vKey, int scanCode, int flags, int message, long device)
    {
        public long AtMs { get; } = atMs;
        public int VKey { get; } = vKey;
        public int ScanCode { get; } = scanCode;
        public int Flags { get; } = flags;
        public int Message { get; } = message;
        public long Device { get; } = device;

        public string Describe(long hookReferenceMs) =>
            $"vk=0x{VKey:X2}({KeyCatalog.Format(VKey)}) scan=0x{ScanCode:X2} flags=0x{Flags:X2} " +
            $"msg=0x{Message:X4} dev=0x{Device:X} 距钩子事件 +{AtMs - hookReferenceMs} ms";
    }

    private const int RecentRawCapacity = 8;
    private readonly RawEvent[] _recentRaw = new RawEvent[RecentRawCapacity];
    private int _recentRawCount;
    private int _recentRawNext;
    private int _loggedRawEvents;

    /// <summary>每次运行最多写多少条"无映射 Raw 报文"日志（这类报文可能每秒几十条，不能刷爆日志）。</summary>
    private const int MaxRawWithoutVKeyLogs = 5;
    private int _suppressedRawWithoutVKeyLogs;

    private void RecordRawEvent(long nowMs, NativeMethods.RawKeyboard key, IntPtr device)
    {
        _recentRaw[_recentRawNext] = new RawEvent(
            nowMs, key.VKey, key.MakeCode, key.Flags, (int)key.Message, device.ToInt64());
        _recentRawNext = (_recentRawNext + 1) % RecentRawCapacity;
        if (_recentRawCount < RecentRawCapacity) _recentRawCount++;
    }

    /// <summary>把最近几个 Raw 事件拼成一行，供"钩子疑似静默"的日志直接判读。</summary>
    private string DescribeRecentRawEvents(int count, long hookReferenceMs)
    {
        var builder = new System.Text.StringBuilder();
        int take = Math.Min(count, _recentRawCount);
        for (int i = take; i >= 1; i--)
        {
            int index = (_recentRawNext - i + RecentRawCapacity * 2) % RecentRawCapacity;
            if (builder.Length > 0) builder.Append(" | ");
            builder.Append(_recentRaw[index].Describe(hookReferenceMs));
        }

        return builder.Length == 0 ? "(无)" : builder.ToString();
    }

    private long AgeOfHookEvent(long nowMs)
    {
        long hookLast = Interlocked.Read(ref _lastHookEventMs);
        long reference = hookLast >= 0 ? hookLast : _hookInstalledAtMs;
        return reference < 0 ? -1 : nowMs - reference;
    }

    /// <summary>
    /// 看门狗：Raw Input 看见按键在流动，而钩子却静默 —— 判定钩子已被系统摘除并重装。
    /// 这是对"低级钩子会静默失效且无法感知"这一文档行为的唯一有效对策。
    ///
    /// 两个调用点：定时器（兜底巡检）与每个 Raw Input 事件（即时判定）。
    /// 即时判定让恢复延迟从"最多一个巡检周期"降到"下一个按键即刻"，代价只是一次两次读取与比较。
    /// </summary>
    private void RunWatchdog() => CheckHookLiveness();

    private void CheckHookLiveness()
    {
        if (_stopping) return;

        // 注意：这里**不能**因为 _hookId == 0 就提前返回 —— 钩子句柄为 0 恰恰是"需要重装"的情形
        // （初始安装失败、或测试模式主动摘除）。从未成功安装过的情况由下面基准为 -1 的判断兜住。
        long now = _clock.NowMs;

        // 输入桌面：锁屏 / UAC 安全桌面 / 会话切换期间 Windows 不会把输入送给普通桌面的钩子，
        // 那段时间的"钩子静默"不是证据（2026-09-19 真机那次判定前 2 秒前台正是 LockApp）。
        // 回来时（离开够久）主动重装一次 —— Windows 完全可能在这期间把钩子摘掉，而我们在里面观察不到
        // （2026-09-22 实测失明 48.7 秒）。
        InputDesktopState desktop = ProbeDesktop(now);

        // S4：探测不可用时不猜。0.1.5 把"打不开"当成"不是我们的桌面"，于是看门狗一直抑制判定 ——
        // 钩子真被摘掉也发现不了。现在这种情况既不判定也不抑制，只计数 + 限流记一行。
        if (desktop == InputDesktopState.Unknown)
        {
            _counters.OnInputDesktopUnknown();
            if (Interlocked.Increment(ref _livenessUnknownLogs) <= MaxLivenessRaceLogs)
            {
                _log.Event("INPUT_DESKTOP_UNKNOWN",
                    $"输入桌面探测不可用（{_desktopDescription}）：这一拍既不做存活判定、也不抑制 —— " +
                    "打不开既可能是安全桌面，也可能是权限不足，两者不能混成一个结论");
            }

            return;
        }

        bool inputOnOurDesktop = desktop == InputDesktopState.Ours;
        if (HandleDesktopTransition(inputOnOurDesktop, now)) return;

        long hookLast = Interlocked.Read(ref _lastHookEventMs);
        long rawLast = Interlocked.Read(ref _lastRawInputMs);

        long hookReference = hookLast >= 0 ? hookLast : _hookInstalledAtMs;

        // 判定逻辑本身是 Kmt.Core 里的纯策略（ChannelLiveness），这里只负责采集证据并执行决定：
        // 判定规则与它的回归用例都在 Core 里，见 docs/M1-ACCEPTANCE.md「看门狗误判与修复」
        // 与 docs/ROADMAP.md 第十一节（2026-09-23 真机复盘后的两条加固：会话感知 + 证据持续）。
        var decision = ChannelLiveness.Decide(
            now, hookReference, rawLast, Interlocked.CompareExchange(ref _rawEventsSinceHook, 0, 0),
            _options.HookSilenceThresholdMs, Interlocked.Read(ref _firstRawEventSinceHookMs), inputOnOurDesktop);

        switch (decision.Verdict)
        {
            case ChannelLiveness.LivenessVerdict.SessionNotOurs:
                _counters.OnLivenessSessionIgnored();
                if (Interlocked.Increment(ref _livenessSessionLogs) <= MaxLivenessRaceLogs)
                {
                    _log.Event("LIVENESS_SESSION_IGNORED",
                        "输入不在我们的桌面上（锁屏/UAC 安全桌面/会话切换）—— 这段输入不会送给普通桌面的钩子，" +
                        "因此不做存活判定。" + DescribeLivenessContext(decision));
                }
                return;

            case ChannelLiveness.LivenessVerdict.RawAheadButThin:
                // "空闲后第一次按键"的形态：Raw 抢在钩子回调之前到达，但证据不足，绝不能重装。
                _counters.OnLivenessRaceIgnored();
                if (Interlocked.Increment(ref _livenessRaceLogs) <= MaxLivenessRaceLogs)
                {
                    _log.Event("LIVENESS_RACE_IGNORED",
                        $"钩子距上次事件 {decision.HookAgeMs} ms、Raw 已领先 {decision.RawLeadMs} ms，但期间只有 " +
                        $"{decision.RawEventsSinceHook} 个 Raw 事件（需 ≥{ChannelLiveness.MinimumRawEventsSinceHook} 个）" +
                        "—— 判定证据不足，不重装。最近 Raw 事件：" + DescribeRecentRawEvents(2, hookReference));
                }
                return;

            case ChannelLiveness.LivenessVerdict.RawAheadTooBrief:
                // "回到电脑前的头几个键"的形态（真机 5 次全是它）：事件数够了，但分歧只持续了一次突发。
                _counters.OnLivenessBriefIgnored();
                if (Interlocked.Increment(ref _livenessBriefLogs) <= MaxLivenessRaceLogs)
                {
                    _log.Event("LIVENESS_BRIEF_IGNORED",
                        $"Raw 已领先 {decision.RawLeadMs} ms、窗口内 {decision.RawEventsSinceHook} 个事件，但分歧只持续了 " +
                        $"{decision.DivergenceSpanMs} ms（需 ≥{ChannelLiveness.MinimumDivergenceSpanMs} ms）" +
                        "—— 一次突发不构成证据，不重装。最近 Raw 事件：" + DescribeRecentRawEvents(3, hookReference));
                }
                return;

            case ChannelLiveness.LivenessVerdict.HookDead:
                _log.Warn($"钩子疑似被系统摘除：Raw Input 已比钩子多推进 {decision.RawLeadMs} ms " +
                          $"且期间有 {decision.RawEventsSinceHook} 个事件，立即重装。最近 Raw 事件：" +
                          DescribeRecentRawEvents(3, hookReference));

                // 摘钩成因埋点（ROADMAP 第五节的"钩子被摘除成因区分"）：把"当时输入落在哪个桌面、
                // 是不是远程会话、分歧持续了多久"记成一行 —— 下次真机再出现时，这一行就能区分
                // 锁屏 / UAC / 远程会话 / 钩子真的被摘（而不是靠猜）。
                _log.Event("HOOK_DROP_CONTEXT", DescribeLivenessContext(decision));

                InstallHook($"看门狗判定钩子静默 {decision.HookAgeMs} ms（期间 Raw Input 有 {decision.RawEventsSinceHook} 个事件，" +
                            $"分歧持续 {decision.DivergenceSpanMs} ms）", HookInstallReason.WatchedDrop);
                return;

            default:
                return;
        }
    }

    /// <summary>
    /// 输入桌面探测（带缓存）：热路径上不做内核往返，最多每 <see cref="DesktopProbeTtlMs"/> 毫秒探一次。
    /// S4：返回三态 —— Unknown 表示探测本身不可用，调用方必须既不判定也不抑制。
    /// </summary>
    private InputDesktopState ProbeDesktop(long now)
    {
        if (_lastDesktopProbeMs >= 0 && now - _lastDesktopProbeMs < DesktopProbeTtlMs)
        {
            return _lastDesktopProbeState;
        }

        InputDesktopState state = InputDesktopProbe.ProbeCurrentInput(out string description);
        _lastDesktopProbeMs = now;
        _lastDesktopProbeState = state;
        _desktopDescription = description;
        return state;
    }

    /// <summary>
    /// 输入桌面的"离开 / 回来"迁移。返回 true 表示刚刚重装了钩子（调用方应当结束本次判定）。
    /// </summary>
    private bool HandleDesktopTransition(bool inputOnOurDesktop, long now)
    {
        long awaySince = _inputDesktopAwaySinceMs;
        InputDesktopAction action = InputDesktopWatch.Observe(inputOnOurDesktop, now, ref awaySince);
        long awayMs = awaySince < 0 && _inputDesktopAwaySinceMs >= 0 ? now - _inputDesktopAwaySinceMs : -1;
        _inputDesktopAwaySinceMs = awaySince;

        switch (action)
        {
            case InputDesktopAction.MarkedAway:
                _counters.OnInputDesktopAway();
                _log.Event("INPUT_DESKTOP_LEFT",
                    $"输入不再落在本会话的桌面上（{_desktopDescription}）：锁屏/UAC 安全桌面/会话切换期间" +
                    "不做存活判定，回到本桌面时会主动重装一次钩子");
                return false;

            case InputDesktopAction.ReturnedReinstall:
                _counters.OnInputDesktopReturn();
                _log.Event("INPUT_DESKTOP_RETURNED",
                    $"输入桌面回来了（{_desktopDescription}，离开 {awayMs} ms）：主动重装钩子并清空输入状态 —— " +
                    "离开期间 Windows 可能把钩子摘掉，而我们在那期间观察不到");
                InstallHook("输入桌面回来了（锁屏/UAC/会话切换结束）", HookInstallReason.Planned);
                return true;

            default:
                return false;
        }
    }

    /// <summary>判定上下文的成因埋点（一行说清"当时是什么环境"）。</summary>
    private string DescribeLivenessContext(ChannelLiveness.Decision decision) =>
        $"输入桌面={_desktopDescription}；会话={(InputDesktopProbe.IsRemoteSession() ? "远程" : "本地")}；" +
        $"钩子静默={decision.HookAgeMs} ms；Raw 领先={decision.RawLeadMs} ms；" +
        $"窗口内 Raw 事件={decision.RawEventsSinceHook} 个；分歧持续={decision.DivergenceSpanMs} ms" +
        (_inputDesktopAwaySinceMs >= 0
            ? $"；当前正处于离开状态（已 {_clock.NowMs - _inputDesktopAwaySinceMs} ms）"
            : "");

    public void Stop()
    {
        _stopping = true;
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.PostMessageW(_hwnd, NativeMethods.WmClose, IntPtr.Zero, IntPtr.Zero);
        }

        _thread?.Join(TimeSpan.FromSeconds(3));
    }

    private void Cleanup()
    {
        try
        {
            if (_rawInputBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_rawInputBuffer);
                _rawInputBuffer = IntPtr.Zero;
            }
            if (_hook.IsInstalled)
            {
                _hook.Uninstall();
                _log.Event("HOOK_REMOVED", "输入线程退出，钩子已卸载");
            }

            if (_hwnd != IntPtr.Zero)
            {
                NativeMethods.KillTimer(_hwnd, new IntPtr(1));
                NativeMethods.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            _log.Error("卸载钩子/销毁窗口失败", ex);
        }
    }

    public void Dispose()
    {
        Stop();
        _ready.Dispose();
    }
}
