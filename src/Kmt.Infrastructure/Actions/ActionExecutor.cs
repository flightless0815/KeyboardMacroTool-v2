using System.Diagnostics;
using System.Text.Json;
using Kmt.Contracts;
using Kmt.Contracts.Actions;
using Kmt.Core.Model;
using Kmt.Infrastructure.Plugins;

namespace Kmt.Infrastructure.Actions;

/// <summary>执行器对外报告事件的方式（由引擎接上 IPC 事件总线与日志）。</summary>
public interface IActionEventSink
{
    /// <summary>动作执行失败（校验不过 / 抛异常 / 超时 / 插件已熔断）。</summary>
    void ActionFailed(string macroId, string actionId, string pluginId, string reason, string message);

    /// <summary>某个插件的动作目录发生了变化（加载完成 / 熔断）。</summary>
    void ActionsChanged(string reason);
}

/// <summary>试运行结果。</summary>
public sealed record ActionRunOutcome(bool Ok, string Message, long ElapsedMs, bool TimedOut = false, string? Error = null,
    bool DeclaredBudget = false);

/// <summary>
/// 动作执行器：**专用线程 + 环形队列**。
///
/// 为什么必须这样（M1 的硬约束）：钩子回调里只允许常数级工作。动作可以启动程序、注入上千个字符、
/// 甚至卡住 —— 一旦在钩子线程上执行，Windows 会因为回调超时把钩子静默摘除（`LowLevelHooksTimeout`），
/// 表现就是"热键忽然全都不灵了"。所以：钩子线程只做"写一个下标 + 通知一次"，其余全在这条线程上。
///
/// 超时与熔断（边界：单动作 2 秒、同一插件连续失败 5 次会话内熔断）：
/// 插件的代码不可信 —— 它可能永不返回。超时靠 `Task.Wait(超时)` 判定，插件若真的不返回，
/// 会泄漏一个线程池线程；**泄漏上限 = 熔断阈值**（连续失败 5 次后该插件的动作不再入队），
/// 这是"坏插件不拖垮引擎"能够成立所付出的代价，写在边界里。
/// </summary>
public sealed class ActionExecutor : IDisposable
{
    private const int QueueSize = 1024;
    private const int QueueMask = QueueSize - 1;

    /// <summary>
    /// 队列里这一格是"松开作业"的标志位（动作侧的下标不可能这么大：宏数是万级以内）。
    /// 为什么把作业种类编进同一个 int：钩子线程上不允许分配，而"按下"与"松开"共用同一个
    /// 无锁环形队列是最省的做法 —— 编码方式写在这里，别处只经过 <see cref="EnqueueRelease"/>。
    /// </summary>
    private const int ReleaseFlag = 1 << 30;

    private readonly Dictionary<string, LoadedActionRef> _actions;
    private readonly Func<int, MacroDefinition?> _macroLookup;
    private readonly IActionEventSink _sink;
    private readonly Action<string>? _log;

    private readonly int[] _queue = new int[QueueSize];
    private readonly AutoResetEvent _signal = new(false);
    private readonly object _enqueueGate = new();
    private readonly Dictionary<string, int> _failureCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _fused = new(StringComparer.OrdinalIgnoreCase);

    private long _head;
    private long _tail;
    private long _dropped;
    private Thread? _thread;
    private volatile bool _stopping;

    public ActionExecutor(
        IReadOnlyList<LoadedAction> actions,
        Func<int, MacroDefinition?> macroLookup,
        IActionEventSink sink,
        Action<string>? log = null,
        int timeoutMs = 2000,
        int failureThreshold = 5,
        string? dataDirectory = null)
    {
        _macroLookup = macroLookup;
        _sink = sink;
        _log = log;
        TimeoutMs = timeoutMs;
        FailureThreshold = failureThreshold;
        DataDirectory = dataDirectory ?? "";

        _actions = new Dictionary<string, LoadedActionRef>(StringComparer.OrdinalIgnoreCase);
        foreach (LoadedAction action in actions)
        {
            _actions[action.Descriptor.Id] = new LoadedActionRef(action.PluginId, action.Action, action.Descriptor);
        }
    }

    public int TimeoutMs { get; }

    public int FailureThreshold { get; }

    /// <summary>交给插件的配置目录（<see cref="IActionContext.DataDirectory"/>）。</summary>
    public string DataDirectory { get; }

    /// <summary>
    /// 执行计数。**必须从字段读**：早先写成了自动属性，而实际自增的是私有字段 ——
    /// 于是这些计数永远是 0，连"熔断后没有再执行"这种断言都会因为 0==0 而假通过（被自测抓到的）。
    /// </summary>
    public long Executed => Interlocked.Read(ref _executedCount);

    public long Failed => Interlocked.Read(ref _failedCount);

    public long TimedOut => Interlocked.Read(ref _timedOutCount);

    /// <summary>收尾（触发键松开）次数。与 <see cref="Executed"/> 分开计数：收尾不经过熔断与校验。</summary>
    public long Released => Interlocked.Read(ref _releasedCount);

    public long Dropped => Interlocked.Read(ref _dropped);

    public IReadOnlyCollection<string> FusedPlugins => _fused;

    public void Start()
    {
        if (_thread is not null) return;

        _thread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "kmt-action-executor",
        };
        _thread.Start();
    }

    /// <summary>
    /// 触发一个宏的动作（**在钩子线程上调用**）：只写一个下标并通知执行线程。
    /// 队列满了就丢弃并计数 —— 宁可少执行一次，也不能在输入回调里等待。
    /// </summary>
    public void Enqueue(int globalMacroIndex)
    {
        if (_stopping || _thread is null) return;

        lock (_enqueueGate)
        {
            if (_tail - _head >= QueueSize)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            _queue[(int)(_tail & QueueMask)] = globalMacroIndex;
            _tail++;
        }

        _signal.Set();
    }

    /// <summary>
    /// 触发键松开：让那条宏的动作收尾（把按住的东西放开）。同样**在钩子线程上调用**。
    ///
    /// 为什么也走队列、不走同步调用：钩子回调里绝不能执行插件代码（见类注释）。
    /// 代价是"松开"与"配置重载"可能交错 —— 极端情况下这次收尾会落到重载后同下标的另一条宏上；
    /// 契约里"重复抬起无害"，而且重载时引擎自己会把还按住的全部兜底收尾（见 EngineHost），
    /// 所以最坏结果也只是多一次无害的抬起。
    /// </summary>
    public void EnqueueRelease(int globalMacroIndex)
    {
        if (_stopping || _thread is null) return;
        if (globalMacroIndex < 0 || globalMacroIndex >= ReleaseFlag) return;

        lock (_enqueueGate)
        {
            if (_tail - _head >= QueueSize)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            _queue[(int)(_tail & QueueMask)] = globalMacroIndex | ReleaseFlag;
            _tail++;
        }

        _signal.Set();
    }

    /// <summary>
    /// 试运行一个动作一次：**不写配置、不改宏状态**。由 IPC 线程调用并等待结果。
    /// </summary>
    public ActionRunOutcome TryRun(string actionId, ActionParameters parameters, string? macroId)
    {
        if (!_actions.TryGetValue(actionId, out LoadedActionRef? entry))
        {
            return new ActionRunOutcome(false, $"动作 {actionId} 不在当前目录里（插件未安装或未加载）", 0,
                Error: IpcErrorCodes.UnknownAction);
        }

        if (!entry.Descriptor.AllowTryRun)
        {
            return new ActionRunOutcome(false,
                $"{entry.Descriptor.DisplayName} 不支持试运行" +
                (entry.Descriptor.Description is { Length: > 0 } description ? $"（{description}）" : ""),
                0, Error: IpcErrorCodes.TryRunNotAllowed);
        }

        if (IsFused(entry.PluginId))
        {
            return new ActionRunOutcome(false, $"插件 {entry.PluginId} 已在本会话内熔断（连续失败达到 {FailureThreshold} 次）",
                0, Error: IpcErrorCodes.Unavailable);
        }

        ActionValidation validation = SafeValidate(entry.Action, parameters);
        if (!validation.Ok)
        {
            return new ActionRunOutcome(false, "参数校验未通过：" + (validation.Message ?? "未说明原因"), 0,
                Error: IpcErrorCodes.BadRequest);
        }

        var stopwatch = Stopwatch.StartNew();
        ActionRunOutcome outcome = RunOnce(entry, parameters, macroId, tryRun: true);
        stopwatch.Stop();

        if (!outcome.Ok) RecordFailure(entry.PluginId, actionId, macroId, outcome);
        return outcome with { ElapsedMs = stopwatch.ElapsedMilliseconds };
    }

    private void WorkerLoop()
    {
        while (!_stopping)
        {
            _signal.WaitOne(200);

            while (true)
            {
                int job;
                lock (_enqueueGate)
                {
                    if (_head >= _tail) break;
                    job = _queue[(int)(_head & QueueMask)];
                    _head++;
                }

                if ((job & ReleaseFlag) != 0) Release(job & ~ReleaseFlag);
                else Execute(job);
            }
        }
    }

    private void Execute(int globalMacroIndex)
    {
        MacroDefinition? macro = _macroLookup(globalMacroIndex);
        if (macro is null) return;

        if (!_actions.TryGetValue(macro.ActionId, out LoadedActionRef? entry))
        {
            // 动作不在目录里（插件没装 / 没加载）：这是配置问题，不是插件故障 —— 记日志但不计失败。
            _log?.Invoke($"宏「{macro.Name}」的动作 {macro.ActionId} 不在动作目录里：本次不执行（装上对应插件即可）");
            return;
        }

        if (IsFused(entry.PluginId)) return;

        // **执行前也要过一遍插件的 Validate**（边界要求：试运行与执行两条路径都要兜底）。
        // 为什么不能在保存时校验过就够了：配置是可手改的文本文件，插件也可能在两次运行之间变了；
        // 执行一个参数明显不合法的动作（例如必填项被清空）会做出"半截事"—— 那比不执行更难收拾。
        // 校验不通过**不计入插件失败数**：这是配置问题，不是插件故障（与试运行的口径一致）。
        ActionValidation validation = SafeValidate(entry.Action, macro.Parameters);
        if (!validation.Ok)
        {
            _log?.Invoke($"宏「{macro.Name}」的动作 {macro.ActionId} 参数校验未通过，本次不执行：{validation.Message ?? "(插件未说明原因)"}");
            return;
        }

        ActionRunOutcome outcome = RunOnce(entry, macro.Parameters, macro.Id, tryRun: false);

        if (!outcome.Ok)
        {
            if (outcome.TimedOut && outcome.DeclaredBudget)
            {
                // 动作自己声明了预算、并且用完了：脚本慢不是插件故障 ——
                // 如实记日志与广播（界面上要看得见），但**不计入熔断**。
                _log?.Invoke($"动作 {macro.ActionId}（宏「{macro.Name}」）用完了自己声明的超时预算：" +
                             "本次已取消；这一类超时不计入插件失败数");
                _sink.ActionFailed(macro.Id, macro.ActionId, entry.PluginId, "timeout", outcome.Message);
            }
            else
            {
                RecordFailure(entry.PluginId, macro.ActionId, macro.Id, outcome);
            }
        }
    }

    private ActionRunOutcome RunOnce(LoadedActionRef entry, ActionParameters parameters, string? macroId, bool tryRun)
    {
        Interlocked.Increment(ref _executedCount);

        // 动作可以按参数声明自己的超时预算（例如 PowerShell 脚本等 30 秒）：
        // 取 max(全局, 声明)，并记住这次用的是"它自己的预算"—— 那种超时不计入熔断（脚本慢不是插件故障）。
        int timeoutMs = TimeoutMs;
        bool declaredBudget = false;

        if (entry.Action is IActionTimeoutBudget budgetAware)
        {
            int declared = SafeDeclaredTimeout(budgetAware, parameters, entry.Descriptor.Id);
            if (declared > timeoutMs)
            {
                timeoutMs = declared;
                declaredBudget = true;
            }
        }

        using var cts = new CancellationTokenSource(timeoutMs);
        var context = new ActionContext(cts.Token, _log, tryRun, DataDirectory);

        try
        {
            Task task = Task.Run(() => entry.Action.ExecuteAsync(context, parameters, cts.Token), cts.Token);

            if (task.Wait(timeoutMs, CancellationToken.None))
            {
                if (task.IsFaulted)
                {
                    Exception error = task.Exception?.GetBaseException() ?? new InvalidOperationException("未知错误");
                    return new ActionRunOutcome(false, "动作抛异常：" + error.Message, 0, Error: "EActionException");
                }

                return new ActionRunOutcome(true, "已执行", 0);
            }

            cts.Cancel();
            Interlocked.Increment(ref _timedOutCount);

            string who = declaredBudget ? "（按动作声明的预算）" : "";
            return new ActionRunOutcome(false, $"动作超时（超过 {timeoutMs} 毫秒）{who}", timeoutMs,
                TimedOut: true, Error: "EActionTimeout", DeclaredBudget: declaredBudget);
        }
        catch (Exception ex)
        {
            return new ActionRunOutcome(false, "执行失败：" + ex.Message, 0, Error: "EActionException");
        }
    }

    /// <summary>问插件"这次需要多少毫秒"；它抛异常或不给正数就按"没有声明"处理（用全局超时）。</summary>
    private int SafeDeclaredTimeout(IActionTimeoutBudget action, ActionParameters parameters, string actionId)
    {
        try
        {
            int declared = action.TimeoutMs(parameters);
            return declared > 0 ? declared : 0;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"动作 {actionId} 的 TimeoutMs 抛异常（按全局超时处理）：{ex.GetType().Name} {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// 同步收尾一条按住的动作，**在调用线程上**执行插件代码。
    ///
    /// 调用点只有引擎的兜底路径（配置换表之前、引擎停止、输入状态失效）—— 那些场合必须
    /// "先放开按键再继续"，不能排队等执行线程。调用方保证此时宏表还没被替换（下标仍指向旧宏）。
    /// </summary>
    public void ReleaseNow(int globalMacroIndex) => Release(globalMacroIndex);

    /// <summary>
    /// 收尾一条"按住"的动作：触发键松开了，把插件按住的东西放开。
    ///
    /// 与 <see cref="Execute"/> 的三条不同（都是为了"别把按键留在按下状态"）：
    ///  · **不熔断跳过**：熔断是"不再按触发键执行"，而收尾是善后 —— 跳过它就等于留下一个卡住的键；
    ///  · **不过 Validate**：参数不合法的按住动作也已经把键按下去了，收尾必须照样执行；
    ///  · 动作不在目录里（插件被卸掉）时只记日志 —— 那时键是插件按下的，宿主无力代它抬起。
    /// </summary>
    private void Release(int globalMacroIndex)
    {
        MacroDefinition? macro = _macroLookup(globalMacroIndex);
        if (macro is null) return;

        if (!_actions.TryGetValue(macro.ActionId, out LoadedActionRef? entry)) return;
        if (entry.Action is not ITriggerReleaseAction aware) return;

        Interlocked.Increment(ref _releasedCount);

        using var cts = new CancellationTokenSource(TimeoutMs);
        var context = new ActionContext(cts.Token, _log, isTryRun: false, DataDirectory);

        try
        {
            Task task = Task.Run(() => aware.OnTriggerReleasedAsync(context, macro.Parameters, cts.Token), cts.Token);
            if (task.Wait(TimeoutMs, CancellationToken.None) && !task.IsFaulted) return;

            Exception? error = task.IsFaulted ? task.Exception?.GetBaseException() : null;
            ActionRunOutcome outcome = error is not null
                ? new ActionRunOutcome(false, "松开时抛异常：" + error.Message, 0, Error: "EActionException")
                : new ActionRunOutcome(false, $"松开超时（超过 {TimeoutMs} 毫秒）", TimeoutMs, TimedOut: true, Error: "EActionTimeout");

            Interlocked.Increment(ref _failedCount);
            _sink.ActionFailed(macro.Id, macro.ActionId, entry.PluginId,
                outcome.TimedOut ? "release-timeout" : "release-exception",
                outcome.Message + "（这个动作按住的东西可能还留在按下状态）");
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failedCount);
            _sink.ActionFailed(macro.Id, macro.ActionId, entry.PluginId, "release-exception",
                "执行失败：" + ex.Message + "（这个动作按住的东西可能还留在按下状态）");
        }
    }

    private void RecordFailure(string pluginId, string actionId, string? macroId, ActionRunOutcome outcome)
    {
        Interlocked.Increment(ref _failedCount);

        int count;
        lock (_failureCounts)
        {
            _failureCounts.TryGetValue(pluginId, out count);
            count++;
            _failureCounts[pluginId] = count;
        }

        string reason = outcome.TimedOut ? "timeout" : "exception";
        _sink.ActionFailed(macroId ?? "", actionId, pluginId, reason, outcome.Message);

        if (count >= FailureThreshold && _fused.Add(pluginId))
        {
            _log?.Invoke($"插件 {pluginId} 连续失败 {count} 次：本次会话内已熔断，它的动作不再执行（重启引擎可恢复）");
            _sink.ActionsChanged($"插件 {pluginId} 已熔断");
        }
    }

    private bool IsFused(string pluginId)
    {
        lock (_failureCounts)
        {
            return _fused.Contains(pluginId);
        }
    }

    private static ActionValidation SafeValidate(IMacroAction action, ActionParameters parameters)
    {
        try
        {
            return action.Validate(parameters) ?? ActionValidation.Valid;
        }
        catch (Exception ex)
        {
            return ActionValidation.Invalid("插件的 Validate 抛异常：" + ex.Message);
        }
    }

    /// <summary>把参数交给插件的 Normalize（旧字段归并）。宿主不认任何具体动作，规则全在插件里。</summary>
    public static ActionParameters Normalize(IMacroAction action, ActionParameters parameters, Action<string>? log)
    {
        try
        {
            return action.Normalize(parameters) ?? parameters;
        }
        catch (Exception ex)
        {
            log?.Invoke($"插件的 Normalize 抛异常（保留原参数）：{ex.GetType().Name} {ex.Message}");
            return parameters;
        }
    }

    private long _executedCount;
    private long _failedCount;
    private long _timedOutCount;
    private long _releasedCount;

    private sealed record LoadedActionRef(string PluginId, IMacroAction Action, ActionDescriptor Descriptor);

    public void Dispose()
    {
        _stopping = true;
        _signal.Set();

        try
        {
            _thread?.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 收尾失败不影响退出
        }

        _signal.Dispose();
    }

    /// <summary>
    /// 宿主给插件的能力实现：注入文本/按键、启动程序、写日志、取消。
    /// 插件因此不必自己 P/Invoke，也不必引用 Infrastructure。
    /// </summary>
    private sealed class ActionContext : IActionContext
    {
        private readonly Action<string>? _log;

        public ActionContext(CancellationToken cancellationToken, Action<string>? log, bool isTryRun, string dataDirectory)
        {
            CancellationToken = cancellationToken;
            _log = log;
            IsTryRun = isTryRun;
            DataDirectory = dataDirectory;
        }

        public CancellationToken CancellationToken { get; }

        public bool IsTryRun { get; }

        public string DataDirectory { get; }

        public void TypeText(string text) => Input.InputInjector.TypeText(text);

        public void SendKeys(string hotkeyText)
        {
            if (!Core.Triggers.HotkeyParser.TryParseKeys(hotkeyText, out List<int> keys, out string? error) || keys.Count == 0)
            {
                throw new InvalidOperationException("无法解析的热键：" + (error ?? hotkeyText));
            }

            if (keys.Count == 1) Input.InputInjector.Tap(keys[0]);
            else Input.InputInjector.Chord(keys);
        }

        /// <summary>
        /// 按住一个键。**只接受单个按键**（含不带别的键的修饰键，例如 <c>Rctrl</c>）：
        /// "按住"在语义上就是"这一个键一直按着"，多键组合没有对应的系统状态。
        /// 组合键该用 <see cref="SendKeys"/>（敲一下）。
        /// </summary>
        public void KeyDown(string keyText) => Input.InputInjector.KeyDown(ParseSingleKey(keyText, nameof(KeyDown)));

        public void KeyUp(string keyText) => Input.InputInjector.KeyUp(ParseSingleKey(keyText, nameof(KeyUp)));

        private static int ParseSingleKey(string keyText, string what)
        {
            if (!Core.Triggers.HotkeyParser.TryParseKeys(keyText, out List<int> keys, out string? error) || keys.Count == 0)
            {
                throw new InvalidOperationException($"无法解析的按键（{what}）：" + (error ?? keyText));
            }

            if (keys.Count != 1)
            {
                throw new InvalidOperationException(
                    $"{what} 只接受单个按键（收到 {keys.Count} 个：{keyText}）；组合键请用敲一下的 SendKeys");
            }

            return keys[0];
        }

        public void Launch(string path, string arguments)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("要启动的程序路径为空");

            try
            {
                // 0.1.5.2：权限与目标分类都交给 ChildProcessLauncher ——
                // 引擎未提权就是原来的 ShellExecute；引擎提权时 exe 类降权启动、其余交 explorer 转交。
                Processes.ChildProcessLauncher.LaunchShellStyle(path, arguments ?? "");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // 1223 = ERROR_CANCELLED：这个程序要求管理员权限（manifest 写的是 requireAdministrator），
                // 系统弹出 UAC 而它被取消（或无人确认）—— 真机日志里曾经只留下"操作已被用户取消"，
                // 使用者看不出该怎么办。这里换成一句能直接照做的话（0.1.5.1，0.1.5.2 补上"提权后也要显式勾选"）。
                throw new InvalidOperationException(
                    $"「{System.IO.Path.GetFileName(path)}」要求管理员权限：系统弹出的 UAC 被取消或未确认。" +
                    "三条路任选：① 在 UAC 弹窗上点「是」；② 在这个动作里勾上「以管理员身份启动」" +
                    "（由 runas 启动，每次都会弹 UAC）；③ 用托盘的「以管理员身份重启」把引擎本身提权，" +
                    "**并同样勾上「以管理员身份启动」** —— 0.1.5.2 起引擎提权后不再把管理员身份悄悄传给子进程。", ex);
            }
        }

        /// <summary>
        /// 启动子进程（0.1.5.2）：权限由 <see cref="Processes.ChildProcessLauncher"/> 统一决定 ——
        /// 引擎提权时这里默认把子进程降回普通权限，插件要管理员必须显式写 <c>Elevate=true</c>。
        /// </summary>
        public IChildProcessHandle StartChildProcess(ChildProcessSpec spec) =>
            Processes.ChildProcessLauncher.Start(spec);

        public void Log(string message) => _log?.Invoke("[plugin] " + message);
    }
}
