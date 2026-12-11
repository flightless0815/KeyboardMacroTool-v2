using System.Text;
using System.Text.Json;
using Kmt.Contracts;
using Kmt.Core.Config;
using Kmt.Core.Input;
using Kmt.Core.Keys;
using Kmt.Core.Model;
using Kmt.Core.Triggers;
using Kmt.Contracts.Actions;
using Kmt.Infrastructure.Actions;
using Kmt.Infrastructure.Config;
using Kmt.Infrastructure.Plugins;
using Kmt.Infrastructure.Diagnostics;
using Kmt.Infrastructure.Input;
using Kmt.Infrastructure.Ipc;

namespace Kmt.Engine;

/// <summary>
/// 引擎主体：装配配置、触发判定、输入宿主与计数/日志，并周期性写运行状态。
/// M1 只判定触发并记录，不执行任何动作（动作与插件从 M3 起）。
/// </summary>
public sealed class EngineHost : IDisposable, IIpcEngine
{
    private readonly EngineOptions _options;
    private readonly RuntimeCounters _counters = new();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private readonly long _startedMonoMs = MonotonicClock.NowMs;

    /// <summary>
    /// 当前顶层预设下**每个应用套一个触发引擎**，在配置加载时一次性编译好。
    ///
    /// 为什么这样设计：应用套要"按前台软件自动切换"，而按键路径上不允许重新编译宏（分配 + 毫秒级开销，
    /// M1 的 26 毫秒回调尾巴就是这么来的）。预编译之后，按键路径只剩"查一次表 + 选一个引擎"，
    /// 既做得到"按键永远用最新值"，也守住了"钩子线程零分配"的约束。
    /// </summary>
    private readonly Dictionary<string, AppSetRuntime> _appSets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>进程名（已归一化）→ 应用套 id；按声明顺序先到先得（顺序即优先级）。</summary>
    private readonly Dictionary<string, string> _processIndex = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前顶层预设下所有应用套的宏，展平成一张表：触发环形缓冲存它的下标，跨套也不会歧义。</summary>
    private readonly List<MacroDefinition> _macroTable = new();

    private readonly ForegroundWatcher _foreground = new();

    private string? _defaultAppSetId;
    private string? _lockedAppSetId;
    private string _runtimeAppSetId = "";
    private string? _lastForegroundProcess;
    private int _appSetSwitchPending;
    private int _appSetSwitchLogBudget = 50;

    /// <summary>最近一次切套的来源与去向（在切套的那一刻记下，供非热路径补日志/事件）。</summary>
    private string _appSetSwitchFromId = "";
    private string _appSetSwitchToId = "";
    private string _appSetSwitchReason = "foreground";

    /// <summary>是否记录每次触发。运行期可改（界面保存 settings.logTriggers 后立即生效）。</summary>
    private volatile bool _logTriggers = true;

    private int _availableMacroCount;
    private int _compiledMacroCount;
    private readonly List<string> _compileWarnings = new();

    /// <summary>一个应用套的运行时：引擎 + 「局部宏下标 → 全局宏表下标」的映射。</summary>
    private sealed class AppSetRuntime
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required TriggerEngine Engine { get; init; }
        public required int[] GlobalIndex { get; init; }
    }

    /// <summary>最近的错误（环形，最多 10 条），IPC 的 GetState 会把它带给界面。</summary>
    private readonly Queue<string> _recentErrors = new();
    private const int MaxRecentErrors = 10;

    /// <summary>配置修订号：启动为 1，每次成功重载 +1（界面对齐"我手上这份宏文档是否过期"）。</summary>
    private long _revision = 1;

    private EngineLog? _log;
    private ConfigStore? _store;
    private PluginHost? _pluginHost;
    private ActionExecutor? _executor;

    /// <summary>
    /// 正在进行的热键录制（没有在录时为 null）。**会被钩子线程读**，所以只能通过
    /// <see cref="Volatile"/> 读写整体替换，绝不在原对象上做跨线程的部分更新。
    /// </summary>
    private HotkeyRecordingSession? _recording;

    /// <summary>
    /// leader 延迟窗口：具体键（Copilot/F23）按下先扣住，看后续是走宏还是还给系统。
    /// 只在钩子线程内使用（与 TriggerEngine 相同的线程约定）。
    /// </summary>
    private readonly LeaderHoldSession _leaderHold = new();

    /// <summary>
    /// 按住登记表（触发键按住 → 松开时让动作收尾）。容量按"一个人一次能按住的组合数"给，不是宏数：
    /// 要登记一条按住，就必须真的按着那条宏的触发键。
    /// </summary>
    private readonly TriggerHoldRegistry _holds = new(32);

    private readonly int[] _holdDrain = new int[32];

    /// <summary>
    /// 每条宏的动作要不要"触发键松开"回调（按全局宏下标）。
    /// 为什么在配置重载时**预先算好**而不是触发时问插件：钩子线程上不能调用插件代码
    /// （见 <see cref="ActionExecutor"/> 的类注释）。插件抛异常按"不要"处理，不影响加载配置。
    /// </summary>
    private bool[] _holdWanted = Array.Empty<bool>();

    /// <summary>"声明了按住但没开吞键"只警告一次（那是一条会按每次触发重复刷屏的诊断）。</summary>
    private bool _warnedHoldWithoutSwallow;

    private ActionCatalog? _catalog;
    private InputHost? _input;
    private IpcPipeServer? _ipc;
    private ToastHost? _toast;

    /// <summary>
    /// 全局「启用宏」开关（M3b）。**只在本会话有效、不写配置** —— 关掉宏是"我现在不想让宏生效"，
    /// 不是"把配置改成永久停用"；引擎/机器重启后恢复为启用（v1 就是这个口径）。
    /// </summary>
    private bool _macrosActive = true;
    private System.Threading.Timer? _statusTimer;
    private System.Threading.Timer? _hookDropTimer;
    private System.Threading.Timer? _shutdownSimulationTimer;
    private System.Threading.Timer? _heartbeatTimer;
    private System.Threading.Timer? _foregroundTimer;
    private ConfigLoadResult? _config;
    private string? _lastError;
    private string _statusPath = "";
    private int _stopped;

    /// <summary>
    /// 已进入停止流程（0.2.0 A1）。一旦置位，状态写入就不再刷新会话标记 ——
    /// 否则一个"正在飞"的状态回调会在清理之后把标记写回来，下次启动按"未正常结束"再记一遍。
    /// </summary>
    private volatile bool _stopping;

    /// <summary>按键热路径是否已预热（0.2.1）：只在第一次加载配置时做一次。</summary>
    private bool _hotPathWarmed;

    /// <summary>会话标记的刷新节流（R1）：默认每 6 次状态写入刷一次（5 秒 → 约 30 秒）。</summary>
    private const int MarkerRefreshEveryStatusWrites = 6;
    private int _statusWritesSinceMarker;

    /// <summary>
    /// 本进程的启动时间（UTC ticks，S9）。写进会话标记，用来识别"同一个 pid 换了进程"，
    /// 否则 PID 复用会让一段已经结束的会话看起来还活着。取不到就为 0（跳过校验）。
    /// </summary>
    private readonly long _processStartTicks = SafeProcessStartTicks();

    private static long SafeProcessStartTicks()
    {
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>诊断日志预算：这两类事件在压测下可能很多，只记录前若干条，计数仍然完整。</summary>
    private int _matchRejectLogBudget = 20;
    private int _keyUpWithoutDownLogBudget = 20;

    /// <summary>
    /// 触发记录环形缓冲（预分配，钩子线程只写数组，不分配内存也不做 IO）。
    /// 记录满了就丢弃并计数 —— 触发次数本身由计数器负责，日志只是给人看的证据。
    /// </summary>
    private const int TriggerRingSize = 4096;
    private const int TriggerRingMask = TriggerRingSize - 1;
    private readonly int[] _triggerRingMacro = new int[TriggerRingSize];
    private readonly int[] _triggerRingKey = new int[TriggerRingSize];
    private readonly long[] _triggerRingTime = new long[TriggerRingSize];
    private long _triggerRingHead;
    private long _triggerRingTail;
    private long _triggerRingDrops;

    /// <summary>状态文件写入的互斥锁（启动、状态定时器、配置重载、停止收尾、关机落账都可能写）。</summary>
    private readonly object _statusLock = new();


    public EngineHost(EngineOptions options)
    {
        _options = options;
    }

    public RuntimeCounters Counters => _counters;

    /// <summary>写一行引擎日志（供托盘等外部入口记录"用户做了什么"）。</summary>
    public void LogEvent(string category, string message) => _log?.Event(category, message);

    public string ConfigDirectory => _options.ConfigDirectory;

    public string LogDirectory => Path.Combine(_options.ConfigDirectory, "logs");

    public string StatusFilePath => _statusPath;

    public bool ConfigHealthy => _config?.IsHealthy ?? false;

    /// <summary>当前顶层预设（v3 两层模型的上层）。</summary>
    public PresetEntry? ActivePreset => _config?.Document.ActivePreset();

    /// <summary>当前配置文档（配置不可信时为 null）—— 托盘菜单与界面都靠它拿列表。</summary>
    public PresetDocument? Document => _config is { IsHealthy: true } healthy ? healthy.Document : null;

    /// <summary>当前生效的应用套名字（状态条显示用）。</summary>
    public string ActiveAppSetName =>
        _appSets.TryGetValue(_runtimeAppSetId, out AppSetRuntime? runtime) ? runtime.Name : "(无)";

    /// <summary>手动锁定的应用套 id（null = 自动）。</summary>
    public string? LockedAppSetId => _lockedAppSetId;

    /// <summary>全局「启用宏」开关的当前状态（托盘菜单与状态文件都读它）。</summary>
    public bool MacrosActive => _macrosActive;

    /// <summary>开关被切换时通知（托盘菜单据此对齐勾选态；界面的那条走 IPC 事件）。</summary>
    public event Action<bool>? MacrosActiveChanged;

    public event Action<StatusSnapshot>? StatusWritten;

    public event Action<string>? HookReinstalled;

    /// <summary>系统即将关机/注销：主线程收到后应执行优雅停止，让本次会话计入累计挂机记录。</summary>
    public event Action<string>? SystemShutdownRequested;

    /// <summary>
    /// 有人通过 IPC 请求引擎停止（<c>Shutdown</c>）。界面/脚本收到后应退出自己的消息循环：
    /// 落账由引擎在请求线程上先做完（Stop 幂等），这里只负责"让界面也退出去"。
    /// </summary>
    public event Action<string>? StopRequested;

    // ---------------- IIpcEngine：把引擎能力交给管道服务端 ----------------

    public string Profile => _options.Profile;

    public string EngineVersion => typeof(EngineHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public bool NoHook => _options.NoHook;

    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>引擎已运行的毫秒数（单调时钟，不受改系统时间影响）。</summary>
    public long UptimeMs => MonotonicClock.NowMs - _startedMonoMs;

    public IpcMessage BuildState()
    {
        StatusSnapshot status = Snapshot();

        var counters = new IpcCounters(
            status.HookInstalls,
            status.HookReinstalls,
            status.KeyEvents,
            status.TriggersFired,
            status.RawInputEvents,
            status.RawEventsWithoutVKey,
            status.SlowCallbacks,
            status.MaxCallbackMicros,
            status.StateResets,
            status.LivenessRacesIgnored,
            status.ConfigReloads,
            status.StateResetsByInvalidation,
            status.StateResetsByAppSetSwitch);

        string[] lastErrors;
        lock (_recentErrors) lastErrors = _recentErrors.ToArray();

        // 配置文档原样给出（引擎是唯一真源）；配置不可用时给一个空的 v2 文档，让界面有东西可渲染。
        JsonElement macros = _config is not null
            ? ConfigStore.ToJsonElement(_config.Document)
            : JsonSerializer.SerializeToElement(new { version = 2, macros = Array.Empty<object>() });

        return new StateMessage(
            Revision,
            status.ConfigSource,
            status.ConfigHealthy,
            macros,
            counters,
            lastErrors,
            status.HookInstalled,
            _options.NoHook,
            status.WrittenAt.ToString("o"),
            string.IsNullOrEmpty(status.ActivePresetId) ? null : status.ActivePresetId,
            string.IsNullOrEmpty(status.ActivePresetName) ? null : status.ActivePresetName,
            string.IsNullOrEmpty(status.ActiveAppSetId) ? null : status.ActiveAppSetId,
            string.IsNullOrEmpty(status.ActiveAppSetName) ? null : status.ActiveAppSetName,
            status.AppSetLocked,
            status.AppSetCount,
            string.IsNullOrEmpty(status.ForegroundProcess) ? null : status.ForegroundProcess,
            status.ConfigError,
            _catalog?.Actions.Count ?? 0,
            _catalog?.Plugins.Count ?? 0,
            _catalog?.FailedPluginCount ?? 0,
            _pluginHost?.PluginsDirectory ?? _options.PluginsDirectory ?? PluginHost.DefaultDirectory,
            _macrosActive,
            status.LogFiles,
            status.LogBytes,
            status.LogLastCleanupAt,
            status.LogLastCleanupDeleted,
            status.LogLastCleanupFreedBytes);
    }

    /// <summary>
    /// 设置全局「启用宏」开关（M3b：界面勾选框 / 托盘菜单 / `toggle_all` 热键三条路都走这里）。
    ///
    /// 三件事必须一起做，少一件就会出现"关了宏但还在吞键"这种更糟的状态：
    ///  · 把新状态推给**每个**应用套的触发引擎（`MacrosActive`）；
    ///  · 清掉正在进行的输入状态与 leader 延迟窗口（否则扣着的键会在关掉之后才结算）；
    ///  · 写日志 + 广播事件 + 弹一次右下角提示 + 刷状态文件（三条入口的状态必须一致）。
    ///
    /// 返回值＝状态是否真的变了（没变就什么都不做，免得刷屏）。
    /// </summary>
    public bool SetMacrosActive(bool active, string reason)
    {
        if (_macrosActive == active) return false;

        _macrosActive = active;

        foreach (AppSetRuntime runtime in _appSets.Values)
        {
            runtime.Engine.MacrosActive = active;
            runtime.Engine.ResetInputState();
        }

        _leaderHold.Cancel();

        _log?.Event("MACROS_ACTIVE", active
            ? $"全局宏开关：已启用（{reason}）"
            : $"全局宏开关：已暂停（{reason}）—— 所有宏停止判定，只有 toggle_all 那条热键仍然有效");

        _toast?.Show(active ? "宏已启用" : "宏已暂停",
            active ? "热键恢复生效（只在本会话内有效）" : "只有「切换全局宏开关」那条热键仍然有效");

        _ipc?.Publish(IpcEventKinds.MacrosActiveChanged, active ? "{\"active\":true}" : "{\"active\":false}");
        MacrosActiveChanged?.Invoke(active);
        WriteStatusFile();

        return true;
    }

    /// <summary>切换开关（托盘菜单与 `toggle_all` 用它）；返回切换**之后**的状态。</summary>
    public bool ToggleMacrosActive(string reason)
    {
        SetMacrosActive(!_macrosActive, reason);
        return _macrosActive;
    }

    /// <summary>
    /// 自测缝隙（同 <c>MacroListPane.SortByColumn</c> 的做法）：编译后的宏表，含
    /// <see cref="MacroDefinition.IgnoresGlobalSwitch"/> 标记 —— 那条"关了宏还能把宏开回来"靠它，
    /// 而它只在有键盘钩子时才看得出来，所以必须能被自测直接断言。
    /// </summary>
    internal IReadOnlyList<MacroDefinition> MacroTableForTest => _macroTable;

    /// <summary>自测缝隙：目录里的动作实例（用来直接执行原生动作，见 harness 的 PLUGINS 段）。</summary>
    internal IMacroAction? FindActionForTest(string actionId) => _catalog?.FindAction(actionId);

    /// <summary>IPC：界面勾选框设置开关（只改运行期状态，不写配置）。</summary>
    public IpcMessage SetMacrosActive(SetMacrosActiveMessage request)
    {
        SetMacrosActive(request.Active, $"界面：{request.Reason ?? "勾选框"}");
        return new MacrosActiveResultMessage(true, _macrosActive);
    }


    public IpcMessage ReloadFromDisk()
    {
        ReloadConfig();

        StatusSnapshot status = Snapshot();
        return new ReloadResultMessage(
            Revision,
            status.ConfigHealthy,
            status.MacroCount,
            status.CompiledMacroCount,
            status.ConfigWarnings.ToArray(),
            status.ConfigError);
    }

    // ---------------- IIpcEngine：M2b 写路径与运行期切换 ----------------

    /// <summary>审计日志里最多列出多少处改动（磁盘上的完整差异不落库，日志只需要"能读懂"）。</summary>
    private const int MaxAuditChanges = 30;

    /// <summary>回给客户端的改动清单上限（超过时置 truncated=true，改动的总数照实给）。</summary>
    private const int MaxWireChanges = 200;

    /// <summary>
    /// 整档替换：客户端提交完整 v3 文档，引擎负责校验、落盘、重建与审计。
    ///
    /// 失败一律"不碰磁盘"：这类请求来自另一个进程，宁可直接拒绝，也不能出现
    /// "内存里是新配置、磁盘上是旧配置"这种下次启动就丢失的状态。
    /// </summary>
    public IpcMessage ApplyChanges(ApplyChangesMessage request)
    {
        if (_store is null || _log is null) return ChangeNotApplied(IpcErrorCodes.Unavailable, "引擎尚未启动完成");

        if (request.Document.ValueKind != JsonValueKind.Object)
            return ChangeNotApplied(IpcErrorCodes.BadRequest, "document 必须是一个 JSON 对象");

        ConfigReadResult read = ConfigDocumentReader.Read(request.Document.GetRawText());
        if (!read.IsUsable || read.Document is null)
            return ChangeNotApplied(IpcErrorCodes.InvalidConfig, read.Error ?? "配置文档不可用", read.Warnings);

        if (request.BaseRevision != Revision)
        {
            return ChangeNotApplied(IpcErrorCodes.StaleRevision,
                $"baseRevision={request.BaseRevision} 与引擎当前 revision={Revision} 不一致：请重新 GetState 后再改",
                read.Warnings);
        }

        if (_config is { IsHealthy: false })
        {
            return ChangeNotApplied(IpcErrorCodes.ReadOnly,
                "磁盘上的配置当前不可用（" + (_config.Error ?? "未知原因") + "），拒绝覆写：请先修好 engine.json",
                read.Warnings);
        }

        return ApplyDocument(read.Document, "IPC ApplyChanges" + (string.IsNullOrWhiteSpace(request.Note) ? "" : $"（{request.Note}）"), read.Warnings);
    }

    /// <summary>切换顶层宏配置：写 settings.activePresetId 并落盘，同时解除应用套手动锁定。</summary>
    public IpcMessage SelectPreset(SelectPresetMessage request)
    {
        if (_store is null || _log is null) return SwitchNotApplied(IpcErrorCodes.Unavailable, "引擎尚未启动完成");

        PresetDocument? current = _config is { IsHealthy: true } healthy ? healthy.Document : null;
        if (current is null) return SwitchNotApplied(IpcErrorCodes.ReadOnly, "当前配置不可用（只读模式），无法切换宏配置");

        PresetEntry? preset = current.FindPreset(request.PresetId);
        if (preset is null) return SwitchNotApplied(IpcErrorCodes.NotFound, $"没有找到顶层宏配置「{request.PresetId}」");

        if (!string.Equals(current.Settings.ActivePresetId, preset.Id, StringComparison.OrdinalIgnoreCase))
        {
            PresetDocument? updated = DeepCopy(current);
            if (updated is null) return SwitchNotApplied(IpcErrorCodes.Unavailable, "复制当前配置失败");

            updated.Settings.ActivePresetId = preset.Id;

            IpcMessage applied = ApplyDocument(updated, $"切换顶层宏配置「{preset.Name}」", Array.Empty<string>());
            if (applied is ChangeAppliedMessage { Applied: false } failure)
            {
                return SwitchNotApplied(failure.Error ?? IpcErrorCodes.Unavailable,
                    failure.Error == IpcErrorCodes.StaleRevision ? "配置在切换过程中被改动，请重试" : "切换顶层宏配置失败");
            }
        }

        // M2b 边界：手动锁定只在当前顶层内有效，换顶层即解除。
        bool wasLocked = _lockedAppSetId is not null;
        _lockedAppSetId = null;

        // 立刻按新顶层重解析应用套，不等下一次轮询 —— 否则界面会先看到"旧应用套"闪一下。
        PollForeground();

        _log.Event("PRESET_CHANGED",
            $"顶层宏配置切换为「{preset.Name}」；当前应用套 {ActiveAppSetName}" + (wasLocked ? "（原手动锁定已解除）" : ""));
        WriteStatusFile();
        PublishPresetChanged(preset);

        return BuildSwitchResult(true, null);
    }

    /// <summary>手动选择应用套（运行期状态，不落盘）；null 表示恢复自动跟随前台。</summary>
    public IpcMessage SelectAppSet(SelectAppSetMessage request)
    {
        PresetEntry? preset = ActivePreset;
        if (preset is null) return SwitchNotApplied(IpcErrorCodes.NotFound, "当前没有可用的顶层宏配置");

        if (request.AppSetId is null)
        {
            bool wasLocked = _lockedAppSetId is not null;
            _lockedAppSetId = null;
            PollForeground();
            _log?.Event("APPSET_UNLOCK", $"恢复自动切换应用套；当前应用套 {ActiveAppSetName}");

            return BuildSwitchResult(true, wasLocked ? null : "当前本来就处于自动切换状态");
        }

        AppSetEntry? app = preset.Apps.FirstOrDefault(a =>
            string.Equals(a.Id, request.AppSetId, StringComparison.OrdinalIgnoreCase));
        if (app is null) return SwitchNotApplied(IpcErrorCodes.NotFound, $"当前顶层下没有应用套「{request.AppSetId}」");

        _lockedAppSetId = app.Id;
        if (TrySwitchAppSet(app.Id, "manual"))
        {
            Volatile.Write(ref _appSetSwitchPending, 1);
            FlushAppSetSwitchLog();
        }

        WriteStatusFile();
        return BuildSwitchResult(true, null);
    }

    // ---------------- 插件与动作（M3a） ----------------

    /// <summary>试运行一个动作一次：不写配置、不改宏状态，只回结果与耗时。</summary>
    public IpcMessage TryRunAction(TryRunActionMessage request)
    {
        if (_executor is null)
        {
            return new TryRunResultMessage(false, "动作执行器未启动（引擎可能以 --no-plugins 运行）", 0,
                Error: IpcErrorCodes.Unavailable);
        }

        ActionRunOutcome outcome = _executor.TryRun(request.ActionId, request.Parameters ?? new ActionParameters(), request.MacroId);
        return new TryRunResultMessage(outcome.Ok, outcome.Message, outcome.ElapsedMs, outcome.TimedOut, outcome.Error);
    }

    /// <summary>
    /// 动作目录（界面渲染动作界面的唯一输入）。目录为空（插件缺失或全部加载失败）时也照常回，
    /// 由界面决定怎么提示 —— 引擎不替界面决定文案。
    /// </summary>
    public IpcMessage GetActions()
    {
        ActionCatalog catalog = _catalog ?? ActionCatalog.Empty(_options.PluginsDirectory ?? PluginHost.DefaultDirectory);
        ActionCatalogSnapshot snapshot = catalog.ToSnapshot();
        return new ActionsMessage(snapshot.ContractVersion, snapshot.PluginsDirectory, snapshot.Actions, snapshot.Plugins);
    }

    /// <summary>
    /// 开始热键录制。
    ///
    /// 三种情况下必须**拒绝**而不是给个假象：
    ///  · 引擎以 <c>--no-hook</c> 启动：没有键盘钩子，什么都录不到；
    ///  · 引擎没有键盘钩子（输入宿主未起来）：同上；
    ///  · 已经在录：重启一段新的（界面重复点"录制"是正常操作）。
    ///
    /// 引擎未开 <c>--allow-swallow</c> 时**仍然允许录制**，但会明确告知：
    /// 录制期间的按键会照原样传给系统（按 Win+S 会弹出搜索），录到的内容仍然可用。
    /// </summary>
    public IpcMessage BeginHotkeyRecording(BeginHotkeyRecordingMessage request)
    {
        if (_options.NoHook || _input is null)
        {
            return new HotkeyRecordingMessage(false, Ok: false, Error: IpcErrorCodes.Unavailable,
                Message: "引擎没有键盘钩子（以 --no-hook 启动）：无法录制热键");
        }

        var session = new HotkeyRecordingSession();
        session.Start(MonotonicClock.NowMs,
            request.TotalTimeoutMs ?? HotkeyRecordingSession.DefaultTotalTimeoutMs,
            request.IdleTimeoutMs ?? HotkeyRecordingSession.DefaultIdleTimeoutMs);

        Volatile.Write(ref _recording, session);

        string? warning = _options.AllowSwallow
            ? null
            : "引擎未允许吞键（未开 --allow-swallow）：录制期间按键仍会传给系统，Win 组合仍会触发系统动作";

        int totalTimeoutMs = request.TotalTimeoutMs ?? HotkeyRecordingSession.DefaultTotalTimeoutMs;

        _log?.Event("HOTKEY_RECORDING",
            $"开始录制热键：录制期间按键全部吞掉，松开所有键结束，Esc 取消；上限 {totalTimeoutMs / 1000} 秒" +
            (warning is null ? "" : $"（注意：{warning}）"));

        return new HotkeyRecordingMessage(true, Ok: true, TotalTimeoutMs: totalTimeoutMs, Message: warning);
    }

    /// <summary>取消正在进行的录制（界面关掉编辑区/失去焦点）。没有在录时也照常回成功。</summary>
    public IpcMessage CancelHotkeyRecording(CancelHotkeyRecordingMessage request)
    {
        HotkeyRecordingSession? session = Volatile.Read(ref _recording);
        if (session is { IsActive: true })
        {
            session.Stop();
            Volatile.Write(ref _recording, null);
            _log?.Event("HOTKEY_RECORDING", "录制被界面取消");
        }

        return new HotkeyRecordingMessage(false, Ok: true);
    }

    /// <summary>
    /// 加载动作插件并建立动作目录与执行器。
    ///
    /// 顺序很讲究：目录必须在配置加载**之前**（配置加载里要问插件"旧参数要不要归并"），
    /// 执行器必须在配置加载**之后**（要读 settings 里的超时/熔断阈值）—— 见 <see cref="Start"/>。
    /// 任何失败都不抛：没有插件的引擎仍然是一个完整的引擎（照常触发与记录，只是不执行动作）。
    /// </summary>
    private void LoadPluginAssemblies()
    {
        if (_log is null) return;

        string pluginsDirectory = _options.PluginsDirectory ?? PluginHost.DefaultDirectory;

        if (_options.NoPlugins)
        {
            // 引擎原生动作（toggle_all）不依赖插件，照样提供：否则 --no-plugins 下连"把宏关掉"都做不到。
            _catalog = NativeOnlyCatalog(pluginsDirectory);
            _log.Warn("以 --no-plugins 启动：不加载任何动作插件（除引擎原生的「切换全局宏开关」外，宏只触发不执行）");
            return;
        }

        try
        {
            _pluginHost = new PluginHost(pluginsDirectory, message => _log?.Event("PLUGIN", message));
            PluginHostResult result = _pluginHost.Load();

            var descriptors = new List<PluginDescriptor>();
            foreach (LoadedPlugin plugin in result.Plugins)
            {
                descriptors.Add(new PluginDescriptor(plugin.ModuleId, plugin.AssemblyPath, plugin.Sha256,
                    plugin.ContractVersion, plugin.Error, plugin.Actions.Select(a => a.Descriptor.Id).ToList()));

                if (!plugin.Loaded)
                {
                    // S8：这个计数器在 0.1.5 里**全仓没有调用点**，所以永远是 0 ——
                    // 一条"插件加载失败了多少个"的判据，读出来却始终是"没有失败"。
                    _counters.OnPluginLoadFailure();
                    _log.Warn($"插件未加载：{Path.GetFileName(plugin.AssemblyPath)} —— {plugin.Error}");
                    _ipc?.Publish(IpcEventKinds.PluginFailed,
                        $"{{\"moduleId\":{JsonSerializer.Serialize(plugin.ModuleId)}," +
                        $"\"assemblyPath\":{JsonSerializer.Serialize(plugin.AssemblyPath)}," +
                        $"\"error\":{JsonSerializer.Serialize(plugin.Error ?? "")}}}");
                }
            }

            // 引擎原生动作排在前面：它和插件一样进目录（界面照常渲染），但**不发 DLL**。
            var actions = new List<LoadedAction>(result.Actions.Count + 1) { CreateNativeToggleAll() };
            actions.AddRange(result.Actions);

            _catalog = new ActionCatalog(pluginsDirectory, actions, descriptors);

            if (_catalog.Actions.Count <= 1)
            {
                _log.Warn($"插件目录里没有任何可用动作：{pluginsDirectory} —— " +
                          "除引擎原生的「切换全局宏开关」之外没有动作，宏的动作参数只能只读");
            }

            PublishActionsChanged("插件加载完成");
        }
        catch (Exception ex)
        {
            // 插件体系自身出问题也不能让引擎倒下：降级成"只有引擎原生动作"继续跑。
            _log.Error("加载动作插件失败（降级为只有引擎原生动作）", ex);
            _catalog = NativeOnlyCatalog(pluginsDirectory);
        }
    }

    /// <summary>只有引擎原生动作的目录（`--no-plugins`、插件目录为空或加载抛异常时用）。</summary>
    private ActionCatalog NativeOnlyCatalog(string pluginsDirectory) =>
        new(pluginsDirectory, new[] { CreateNativeToggleAll() }, Array.Empty<PluginDescriptor>());

    /// <summary>
    /// 造出引擎原生动作 `toggle_all`：它读写引擎自己的开关状态（`MacrosActive`），
    /// 所以插件拿不到也不用拿到 —— 这正是它必须是原生动作的原因。
    /// </summary>
    private LoadedAction CreateNativeToggleAll()
    {
        var action = new ToggleAllAction(() => _macrosActive, reason => ToggleMacrosActive(reason));
        return new LoadedAction(NativeActionPluginId, action, action.Describe());
    }

    /// <summary>原生动作在目录里的"插件 id"：只用于日志与统计口径，没有对应的程序集。</summary>
    private const string NativeActionPluginId = "engine";

    /// <summary>
    /// 这个动作是不是"不受全局开关管"的引擎原生豁免动作。
    ///
    /// 只有**引擎自己的**动作才会命中：宿主认自己的原生动作不违反"宿主零内置动作知识"
    /// （那条约束针对的是界面按动作 id 写死面板、以及判定路径特判具体动作）。
    /// </summary>
    private static bool IsAlwaysActiveAction(string? actionId) =>
        string.Equals(actionId, ToggleAllAction.ActionId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 起动作执行器（**必须在配置加载之后**：超时与熔断阈值来自 settings）。
    /// 与插件加载分开，是因为"目录"要早于配置，"执行器"要晚于配置 —— 见 <see cref="Start"/> 里的顺序说明。
    /// </summary>
    private void StartActionExecutor()
    {
        if (_log is null || _catalog is null || _catalog.IsEmpty) return;

        SettingsEntry settings = _config?.Document.Settings ?? new SettingsEntry();
        int timeoutMs = Math.Clamp(settings.ActionTimeoutMs,
            PresetNormalizer.MinActionTimeoutMs, PresetNormalizer.MaxActionTimeoutMs);
        int threshold = Math.Clamp(settings.PluginFailureThreshold,
            PresetNormalizer.MinPluginFailureThreshold, PresetNormalizer.MaxPluginFailureThreshold);

        _executor = new ActionExecutor(_catalog.Actions, MacroAt, new EngineActionSink(this),
            message => _log.Event("ACTION", message), timeoutMs, threshold, _options.ConfigDirectory);
        _executor.Start();

        _log.Event("PLUGINS_LOADED",
            $"插件目录 {_catalog.PluginsDirectory}；可用动作 {_catalog.Actions.Count} 个" +
            $"（{string.Join("、", _catalog.Actions.Select(a => a.Descriptor.Id))}）；" +
            $"失败插件 {_catalog.FailedPluginCount} 个；超时 {timeoutMs} 毫秒；熔断阈值 {threshold} 次");
    }

    /// <summary>执行器按全局宏表下标取宏（触发环形缓冲里存的就是这个下标）。</summary>
    private MacroDefinition? MacroAt(int globalIndex) =>
        globalIndex >= 0 && globalIndex < _macroTable.Count ? _macroTable[globalIndex] : null;

    /// <summary>
    /// 让插件归并它自己的旧参数（例如"打开程序"把 path/args 并进 launches）。
    /// **宿主不认任何具体动作**：规则全在插件的 Normalize 里；这里只负责调用与记录。
    /// 只改内存，落盘交给既有保存路径（避免"启动引擎就悄悄改了用户文件"）。
    /// </summary>
    private void ApplyPluginParameterNormalization(PresetDocument document)
    {
        if (_catalog is null || _catalog.IsEmpty) return;

        int changed = 0;
        foreach (MacroEntry macro in document.AllMacros())
        {
            IMacroAction? action = _catalog.FindAction(macro.Action?.Id);
            if (action is null) continue;

            ActionParameters before = macro.Action!.Parameters;
            ActionParameters after = ActionExecutor.Normalize(action, before, message => _log?.Event("PLUGIN", message));

            if (!ReferenceEquals(before, after))
            {
                macro.Action.Parameters = after;
                changed++;
            }
        }

        if (changed > 0)
        {
            _log?.Event("PARAMS_NORMALIZED", $"插件归并了 {changed} 条宏的旧参数（内存中生效，下次保存时落盘）");
        }
    }

    private void PublishActionsChanged(string reason)
    {
        ActionCatalog catalog = _catalog ?? ActionCatalog.Empty(_options.PluginsDirectory ?? PluginHost.DefaultDirectory);

        _ipc?.Publish(IpcEventKinds.ActionsChanged,
            $"{{\"actionCount\":{catalog.Actions.Count},\"pluginCount\":{catalog.Plugins.Count}," +
            $"\"pluginFailureCount\":{catalog.FailedPluginCount},\"reason\":{JsonSerializer.Serialize(reason)}}}");
    }

    /// <summary>执行器的事件出口：写日志 + 广播给订阅的界面。</summary>
    private sealed class EngineActionSink(EngineHost host) : IActionEventSink
    {
        public void ActionFailed(string macroId, string actionId, string pluginId, string reason, string message)
        {
            host._log?.Warn($"动作执行失败（{reason}）：宏 {macroId} / 动作 {actionId} / 插件 {pluginId} —— {message}");
            host._ipc?.Publish(IpcEventKinds.ActionFailed,
                $"{{\"macroId\":{JsonSerializer.Serialize(macroId)},\"actionId\":{JsonSerializer.Serialize(actionId)}," +
                $"\"pluginId\":{JsonSerializer.Serialize(pluginId)},\"reason\":{JsonSerializer.Serialize(reason)}," +
                $"\"message\":{JsonSerializer.Serialize(message)}}}");
        }

        public void ActionsChanged(string reason) => host.PublishActionsChanged(reason);
    }

    private ChangeAppliedMessage ChangeNotApplied(string code, string message, IReadOnlyList<string>? warnings = null) =>
        new(Revision, false, Array.Empty<IpcConfigChange>(), warnings?.ToArray() ?? Array.Empty<string>(), false, code + "：" + message);

    private SwitchResultMessage SwitchNotApplied(string code, string message) =>
        BuildSwitchResult(false, code + "：" + message);

    private SwitchResultMessage BuildSwitchResult(bool applied, string? error) => new(
        applied,
        ActivePreset?.Id,
        ActivePreset?.Name,
        _runtimeAppSetId.Length == 0 ? null : _runtimeAppSetId,
        _appSets.ContainsKey(_runtimeAppSetId) ? ActiveAppSetName : null,
        _lockedAppSetId is not null,
        error);

    /// <summary>
    /// 落盘 + 应用 + 审计：所有写路径（ApplyChanges / SelectPreset）的唯一出口。
    /// 内容没有实际变化时**不写盘** —— 否则每次点"保存"都会刷一个备份，"回到某一版"这件事会变得很难。
    /// </summary>
    private IpcMessage ApplyDocument(PresetDocument document, string source, IReadOnlyList<string> warnings)
    {
        if (_store is null || _log is null) return ChangeNotApplied(IpcErrorCodes.Unavailable, "引擎尚未启动完成");

        PresetDocument? before = _config is { IsHealthy: true } healthy ? healthy.Document : null;
        IReadOnlyList<ConfigChange> changes = ConfigDiff.Compare(before, document);

        if (changes.Count == 0)
        {
            _log.Event("CONFIG_APPLIED", $"来源 {source}；无实际改动，未写盘（修订号保持 {Revision}）");
            return new ChangeAppliedMessage(Revision, true, Array.Empty<IpcConfigChange>(), warnings.ToArray());
        }

        document.Generator ??= $"kmt-engine/{EngineVersion}";

        try
        {
            _store.Save(document);
        }
        catch (Exception ex)
        {
            _log.Error($"写入 engine.json 失败（磁盘未被改动）：{source}", ex);
            return ChangeNotApplied(IpcErrorCodes.WriteFailed, "写入 engine.json 失败：" + ex.Message, warnings);
        }

        // 磁盘已经变了，内存状态必须同步跟上 —— 这就是"引擎是唯一真源"的落点。
        _config = new ConfigLoadResult(document, false, false, PresetDocument.CurrentVersion,
            _store.EngineConfigPath, null, warnings);
        _counters.OnConfigReloaded();
        RebuildTriggerSets(document);

        var sideEffects = new List<string>(warnings);
        ApplySettingsSideEffects(before?.Settings, document.Settings, sideEffects);

        long revision = Interlocked.Increment(ref _revision);
        WriteStatusFile();

        string listed = string.Join("；", changes.Take(MaxAuditChanges).Select(change => change.ToString()));
        _log.Event("CONFIG_APPLIED",
            $"来源 {source}；修订号 {revision}；改动 {changes.Count} 项：{listed}" +
            (changes.Count > MaxAuditChanges ? $"（另有 {changes.Count - MaxAuditChanges} 项未列出）" : ""));

        PublishConfigApplied(revision, source, changes);

        var wire = changes.Take(MaxWireChanges).Select(change => new IpcConfigChange(
            change.Scope, change.Kind switch
            {
                ConfigChangeKind.Added => "added",
                ConfigChangeKind.Removed => "removed",
                _ => "changed",
            }, change.Path, change.Detail)).ToList();

        return new ChangeAppliedMessage(revision, true, wire, sideEffects.ToArray(), changes.Count > MaxWireChanges);
    }

    /// <summary>
    /// 设置项的**运行期**副作用。能立刻生效的就立刻生效，需要重启的如实说明 ——
    /// 悄悄忽略会让用户在界面里改了却没有任何效果（这类"假开关"是旧版最招人烦的地方之一）。
    /// </summary>
    private void ApplySettingsSideEffects(SettingsEntry? before, SettingsEntry after, List<string> warnings)
    {
        int pollMs = Math.Clamp(after.ForegroundPollMs, PresetNormalizer.MinForegroundPollMs, PresetNormalizer.MaxForegroundPollMs);
        if (before is null || before.ForegroundPollMs != pollMs)
        {
            _foregroundTimer?.Change(TimeSpan.FromMilliseconds(pollMs), TimeSpan.FromMilliseconds(pollMs));
            _log?.Event("SETTINGS_APPLIED", $"前台探测间隔改为 {pollMs} 毫秒（立即生效）");
        }

        _logTriggers = after.LogTriggers;

        // 日志清理策略（0.2.1）：两条都**立即生效**并当场清一次。
        // 旧实现把"保留天数"列进"下次启动才生效"的提示，可它其实早就即时生效了 —— 那是句假话，
        // 会让人以为改了没用、于是反复改/重启。
        if (before is null || before.LogRetainDays != after.LogRetainDays || before.LogMaxMB != after.LogMaxMB)
        {
            LogUsage usage = _log?.ApplyPolicy(after.LogRetainDays, after.LogMaxMB)
                ?? new LogUsage(0, 0, null, 0, 0, 0);
            _log?.Event("SETTINGS_APPLIED",
                $"日志清理策略改为 {(_log?.Policy.Describe() ?? "?")}（立即生效）" +
                $"：删除 {usage.LastDeleted} 个文件，释放 {Kmt.Core.Diagnostics.LogCleanupPlanner.FormatBytes(usage.LastFreed)}，" +
                $"剩余 {usage.Files} 个 / {Kmt.Core.Diagnostics.LogCleanupPlanner.FormatBytes(usage.Bytes)}");
        }

        var needsRestart = new List<string>();
        if (before is null || before.LogVerbose != after.LogVerbose) needsRestart.Add("日志详细度");
        if (before is null || before.TraceKeyCount != after.TraceKeyCount) needsRestart.Add($"按键追踪条数（{after.TraceKeyCount}）");
        if (before is null || before.TraceRawCount != after.TraceRawCount) needsRestart.Add($"Raw Input 追踪条数（{after.TraceRawCount}）");

        if (needsRestart.Count > 0)
        {
            warnings.Add("以下设置已写入配置，但要下次启动引擎才生效：" + string.Join("、", needsRestart));
        }
    }

    /// <summary>深拷贝：切换顶层这类"改一个字段"的写入也必须走整档替换，避免改到引擎正在用的那份内存文档。</summary>
    private static PresetDocument? DeepCopy(PresetDocument document)
    {
        ConfigReadResult copy = ConfigDocumentReader.Read(ConfigStore.ToJsonElement(document).GetRawText());
        return copy.IsUsable ? copy.Document : null;
    }

    private void PublishConfigApplied(long revision, string source, IReadOnlyList<ConfigChange> changes)
    {
        IpcPipeServer? ipc = _ipc;
        if (ipc is null || ipc.SubscriberCount == 0) return;

        var wire = changes.Take(MaxWireChanges).Select(change => new IpcConfigChange(
            change.Scope, change.Kind switch
            {
                ConfigChangeKind.Added => "added",
                ConfigChangeKind.Removed => "removed",
                _ => "changed",
            }, change.Path, change.Detail)).ToList();

        string json = $"{{\"revision\":{revision},\"source\":{JsonSerializer.Serialize(source)}," +
                      $"\"changeCount\":{changes.Count},\"truncated\":{(changes.Count > MaxWireChanges ? "true" : "false")}," +
                      $"\"changes\":{JsonSerializer.Serialize(wire)}}}";

        ipc.Publish(IpcEventKinds.ConfigApplied, json);
    }

    private void PublishPresetChanged(PresetEntry preset)
    {
        IpcPipeServer? ipc = _ipc;
        if (ipc is null || ipc.SubscriberCount == 0) return;

        ipc.Publish(IpcEventKinds.PresetChanged,
            $"{{\"presetId\":{JsonSerializer.Serialize(preset.Id)},\"presetName\":{JsonSerializer.Serialize(preset.Name)}," +
            $"\"revision\":{Revision}}}");
    }

    private void PublishForegroundChanged(string? process)
    {
        IpcPipeServer? ipc = _ipc;
        if (ipc is null || ipc.SubscriberCount == 0) return;

        string appSetName = ActiveAppSetName;
        string appSetId = _runtimeAppSetId;
        bool locked = _lockedAppSetId is not null;

        ipc.Publish(IpcEventKinds.ForegroundChanged,
            $"{{\"process\":{(process is null ? "null" : JsonSerializer.Serialize(process))}," +
            $"\"appSetId\":{JsonSerializer.Serialize(appSetId)},\"appSetName\":{JsonSerializer.Serialize(appSetName)}," +
            $"\"locked\":{(locked ? "true" : "false")}}}");
    }

    /// <summary>应用套切换的留痕（日志 + 事件）。只对"真的换了套"调用，且不区分来源线程。</summary>
    private void PublishAppSetSwitched(string fromAppSetId, string toAppSetId)
    {
        IpcPipeServer? ipc = _ipc;
        if (ipc is null || ipc.SubscriberCount == 0) return;

        string reason = _appSetSwitchReason;
        string toName = ActiveAppSetName;

        // 这条路径也会从钩子线程走到，所以把"拼字符串 + 序列化"挪到线程池上（与慢回调事件同一个处理）。
        ThreadPool.QueueUserWorkItem(_ => ipc.Publish(IpcEventKinds.AppSetSwitched,
            $"{{\"fromAppSetId\":{JsonSerializer.Serialize(fromAppSetId)},\"toAppSetId\":{JsonSerializer.Serialize(toAppSetId)}," +
            $"\"toAppSetName\":{JsonSerializer.Serialize(toName)},\"reason\":{JsonSerializer.Serialize(reason)}}}"));
    }

    /// <summary>
    /// IPC 请求停止：先在同一线程上把会话落账（Stop 幂等），再通知界面退出。
    /// 这与系统关机那条路径同一个道理 —— 落账不能依赖"界面还来得及收尾"。
    /// </summary>
    public void RequestShutdown(string reason)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                Stop(reason);
            }
            catch (Exception ex)
            {
                _log?.Error("IPC 请求停止时落账失败", ex);
            }

            try
            {
                StopRequested?.Invoke(reason);
            }
            catch (Exception ex)
            {
                _log?.Error("通知界面退出失败", ex);
            }
        });
    }

    public bool Start()
    {
        Directory.CreateDirectory(_options.ConfigDirectory);
        _statusPath = Path.Combine(_options.ConfigDirectory, _options.StatusFileName);

        _log = new EngineLog(LogDirectory, "engine", mirrorToConsole: _options.Verbose);
        _log.Event("ENGINE_START", $"实例 {_options.Profile} 启动，进程 {Environment.ProcessId}，配置目录 {_options.ConfigDirectory}");

        _store = new ConfigStore(_options.ConfigDirectory);
        _logTriggers = _options.LogTriggers;

        // 顺序很重要：**插件先于配置加载**。
        // 配置加载里有一件事要问插件 —— "这条宏的旧参数要不要归并"（ApplyPluginParameterNormalization）。
        // 顺序反了的话，第一次迁移（v2/v3 → v4）落盘时目录还是空的，归并没有发生：
        // 用户的配置会被"迁移了但没归一化"地写下去，从此每一份新配置都带着老形状的字段。
        LoadPluginAssemblies();
        LoadConfig();
        StartActionExecutor();   // 执行器要读配置里的超时与熔断阈值，因此必须在配置之后

        // S8：日志保留天数改成配置说了算（0.1.5 硬编码 14 天，UI 里的设置是个假开关）。
        // 0.2.1：再加"按占用"一条策略，并且**加载完就立刻清一次**（不必等到下一次写日志）。
        if (_config is not null)
        {
            LogUsage usage = _log.ApplyPolicy(_config.Document.Settings.LogRetainDays,
                _config.Document.Settings.LogMaxMB);
            _log.Event("LOG_POLICY", $"日志清理策略：{_log.Policy.Describe()}；当前 " +
                $"{usage.Files} 个文件 / {Kmt.Core.Diagnostics.LogCleanupPlanner.FormatBytes(usage.Bytes)}");
        }

        if (_options.NoHook)
        {
            // --no-hook：只做配置与 IPC。用于在挂机实例照常运行时做 IPC 端到端验证 ——
            // 第二个键盘钩子会污染挂机会话的证据（实测两个钩子同时在链上会让后装的漏看事件）。
            _log.Warn("以 --no-hook 启动：本次不安装键盘钩子，只提供配置与 IPC（IPC 测试实例）");
        }
        else
        {
            _input = new InputHost(_log, _counters, new InputHostOptions
            {
                AcceptInjectedInput = _options.AcceptInjectedInput,
                AllowSwallow = _options.AllowSwallow,
                TraceKeyCount = _options.TraceKeyCount,
                LogRawEvents = _options.LogRawEvents,
            });
            _input.KeyEventHandler = OnKeyEvent;
            _input.InputStateInvalidated += OnInputStateInvalidated;
            _input.HookInstalled += OnHookInstalled;
            _input.SlowCallback += OnSlowCallback;
            _input.SystemShutdownRequested += OnSystemShutdownRequested;
        }

        // 诊断：把"按键集合被污染"和"事件流失去同步"变成可计数、可追溯的证据。
        // 这类问题在旧版里只表现为"偶尔失灵"，既无日志也无计数。
        // （每个应用套的引擎在 RebuildTriggerSets 里各自接上这两个回调。）

        if (_input is not null && !_input.Start())
        {
            _lastError = _input.LastError ?? "输入宿主启动超时（钩子未安装成功）";
            NoteError(_lastError);
            _log.Error(_lastError);
            return false;
        }

        _lastError = _input?.LastError;

        // 右下角提示小窗（M3b）：它跑在自己的 STA 线程上，所以 --no-tray 时也能用。
        // 起不来也不影响任何功能 —— ToastHost 内部会退回日志一行。
        _toast = new ToastHost(message => _log?.Event("TOAST", message));

        if (!_options.NoIpc)
        {
            _ipc = new IpcPipeServer(this, _log, new IpcServerOptions
            {
                PipeName = IpcProtocol.PipeNameFor(_options.Profile),
            });
            _ipc.Start();
        }

        // 会话开始标记：引擎若被强行结束（关掉附着的窗口、断电），这个标记会留下来，
        // 报告就能指出"有一场会话没有正常结束、未计入累计"，而不是显得什么都没发生。
        SessionHistoryStore.MarkRunning(_options.ConfigDirectory, _options.Profile, Environment.ProcessId, _startedAt,
            _processStartTicks);
        _statusTimer = new System.Threading.Timer(_ => SafeTick("状态写入", WriteStatusFile), null,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(_options.StatusIntervalSeconds));

        if (_options.HeartbeatSeconds > 0)
        {
            // 心跳用独立定时器：早先把它挂在状态写入的节奏上，两者错相时会跳过一拍，
            // 实际间隔最长会拖到配置值的两倍 —— 而 24 小时日志正是靠这个节奏来判读的。
            var period = TimeSpan.FromSeconds(_options.HeartbeatSeconds);

            // S5：定时器回调必须自己兜住异常 —— 线程池定时器里的未捕获异常会直接终止进程
            // （表现为"引擎偶发消失"，日志里什么都没有）。
            _heartbeatTimer = new System.Threading.Timer(_ => SafeTick("心跳", WriteHeartbeat), null, period, period);
        }

        // 前台进程轮询：应用套"按当前软件自动切换"的输入。按键路径上也会用缓存再核对一次，
        // 所以这里的间隔（settings.foregroundPollMs，默认 300 毫秒）只影响"状态条多快跟上"，
        // 不影响"按键用哪个应用套"。
        _foreground.SimulatedProcessNames = _options.SimulatedForegroundProcesses;
        if (_options.SimulatedForegroundProcesses is { Length: > 0 } simulatedForeground)
        {
            _log.Warn($"验收测试：假装前台进程序列为 [{string.Join(" → ", simulatedForeground.Select(n => n.Length == 0 ? "(无)" : n))}]（不再探测真实前台）");
        }
        int pollMs = Math.Clamp(_config?.Document.Settings.ForegroundPollMs ?? 300,
            PresetNormalizer.MinForegroundPollMs, PresetNormalizer.MaxForegroundPollMs);
        _foregroundTimer = new System.Threading.Timer(_ => SafeTick("前台轮询", PollForeground), null,
            TimeSpan.FromMilliseconds(pollMs), TimeSpan.FromMilliseconds(pollMs));
        PollForeground();

        if (_options.SimulateHookDropAfterSeconds > 0)
        {
            _hookDropTimer = new System.Threading.Timer(_ => SafeTick("模拟摘钩", () =>
            {
                _log?.Warn($"验收测试：{_options.SimulateHookDropAfterSeconds} 秒已到，主动卸载钩子以验证看门狗自愈");
                _input?.SimulateHookDrop();
            }), null, TimeSpan.FromSeconds(_options.SimulateHookDropAfterSeconds), Timeout.InfiniteTimeSpan);
        }

        if (_options.SimulateShutdownAfterSeconds > 0)
        {
            _shutdownSimulationTimer = new System.Threading.Timer(_ => SafeTick("模拟关机", () =>
            {
                _log?.Warn($"验收测试：{_options.SimulateShutdownAfterSeconds} 秒已到，模拟一次系统关机请求");
                OnSystemShutdownRequested("系统关机（模拟，验收测试）");
            }), null, TimeSpan.FromSeconds(_options.SimulateShutdownAfterSeconds), Timeout.InfiniteTimeSpan);
        }

        _log.Event("ENGINE_READY",
            $"{(_options.NoHook ? "无钩子（--no-hook：仅配置与 IPC）" : "钩子已安装")}；" +
            $"顶层预设 {ActivePreset?.Name ?? "(无)"}；可用宏 {_compiledMacroCount}/{_availableMacroCount}；" +
            $"应用套 {_appSets.Count} 个（当前 {ActiveAppSetName}）；" +
            $"吞键={(_options.AllowSwallow ? "允许" : "禁用")}；接受注入={(_options.AcceptInjectedInput ? "是" : "否")}");

        WriteStatusFile();
        return true;
    }

    /// <summary>重新读取配置并重建预编译宏集合。成功即让修订号 +1（IPC 的 revision 语义）。</summary>
    public void ReloadConfig()
    {
        if (_log is null) return;

        LoadConfig();

        long revision = Interlocked.Increment(ref _revision);

        _log.Event("CONFIG_RELOADED", $"宏 {_compiledMacroCount}/{_availableMacroCount} 可用；修订号 {revision}");
        WriteStatusFile();

        _ipc?.Publish(IpcEventKinds.ConfigReloaded,
            $"{{\"revision\":{revision},\"macroCount\":{_availableMacroCount},\"compiledMacroCount\":{_compiledMacroCount}," +
            $"\"healthy\":{(_config?.IsHealthy == true ? "true" : "false")}," +
            $"\"warnings\":{JsonSerializer.Serialize(_compileWarnings)}}}");
    }

    private void LoadConfig()
    {
        if (_store is null || _log is null) return;

        var result = _store.Load();
        _config = result;
        _counters.OnConfigReloaded();

        if (!result.IsHealthy)
        {
            // 关键行为：配置不可信时进入只读模式，绝不覆盖用户文件（旧实现会静默清空配置）。
            // v3 起多一种"不可信"：版本号比引擎新 —— 同样是拒绝读取 + 只读，绝不按"没有宏"处理。
            _lastError = result.Error;
            NoteError("配置不可用，引擎进入只读模式：" + result.Error);
            _log.Error("配置不可用，引擎进入只读模式：" + result.Error);
        }

        // 顺序不能反：**先归并，后编译**。
        // RebuildTriggerSets 会把每条宏编译成 MacroDefinition，参数是那一刻**克隆**的一份
        // （ConfigMigration.ToDefinition），而执行器读的正是这份克隆。先编译后归并的话，
        // 磁盘上的文件与界面显示都是对的，执行器却永远拿着迁移前的老参数 —— 症状是
        // "触发正常、但没有真实动作"（open_app 把整段旧 JSON 当成一个文件路径去启动，
        // 报「系统找不到指定的文件」）。
        ApplyPluginParameterNormalization(result.Document);
        RebuildTriggerSets(result.Document);

        foreach (string warning in result.Warnings)
        {
            _log.Warn(warning);
        }

        if (result.NeedsSave)
        {
            try
            {
                result.Document.Generator = $"kmt-engine/{typeof(EngineHost).Assembly.GetName().Version}";

                // 结构迁移前先留一份带标签的快照：改结构之后回头看"原来长什么样"是最常见也最难补的需求。
                string? snapshot = result.MigratedFromOlderVersion
                    ? _store.BackupEngineFile($"v{result.SourceVersion}")
                    : null;

                _store.Save(result.Document);

                string? legacyBackup = result.MigratedFromLegacy && result.SourcePath is not null
                    ? _store.BackupLegacyFile(result.SourcePath)
                    : null;

                _log.Event("CONFIG_MIGRATED",
                    result.MigratedFromLegacy
                        ? $"已从旧格式 macros.json 迁移到 v{PresetDocument.CurrentVersion}" +
                          $"（旧文件 {result.SourcePath} 未被改写" +
                          (legacyBackup is null ? "）" : $"，快照 {Path.GetFileName(legacyBackup)}）")
                        : $"已把 v{result.SourceVersion} 配置迁移到 v{PresetDocument.CurrentVersion}" +
                          (snapshot is null ? "（迁移前快照生成失败）" : $"（迁移前快照 {Path.GetFileName(snapshot)}）"));
            }
            catch (Exception ex)
            {
                _log.Error("迁移后写入 engine.json 失败（本次运行仍使用内存中的配置）", ex);
            }
        }
    }

    /// <summary>
    /// 按 v3 文档重建"每个应用套一个触发引擎"以及进程名 → 应用套的索引。
    ///
    /// 全部在配置加载/重载时做完，于是按键路径上只剩选引擎与查表（见 <see cref="ActiveRuntime"/>）。
    /// 同时把"手动锁定"收敛一下：锁定的应用套必须真实存在且属于当前顶层预设，否则自动失效。
    /// </summary>
    private void RebuildTriggerSets(PresetDocument document)
    {
        // 换表之前先把还按住的宏收尾：收尾要用**旧**表里的动作与参数（这张表马上就没了）。
        ReleaseHeldTriggers("配置重载");

        // 配置重载/切换预设：候选序列换了，正在进行的延迟窗口立刻作废（不产生回放，因为
        // 那些键本来就是我们扣下的；窗口作废后它们就自然留在系统已扣状态 —— 所以这里只清窗口）。
        _leaderHold.Cancel();

        _appSets.Clear();
        _processIndex.Clear();
        _macroTable.Clear();
        _compileWarnings.Clear();
        _defaultAppSetId = null;
        _availableMacroCount = 0;
        _compiledMacroCount = 0;

        PresetEntry? preset = document.ActivePreset();
        if (preset is null)
        {
            _runtimeAppSetId = "";
            _lockedAppSetId = null;
            _holdWanted = Array.Empty<bool>();
            return;
        }

        foreach (AppSetEntry app in preset.Apps)
        {
            var definitions = new List<MacroDefinition>(app.Macros.Count);
            var globalIndex = new int[app.Macros.Count];

            for (int i = 0; i < app.Macros.Count; i++)
            {
                MacroDefinition definition = ConfigMigration.ToDefinition(app.Macros[i]);

                // 引擎原生豁免动作（toggle_all）不受全局开关管 —— 否则关了宏就再也开不回来。
                definition.IgnoresGlobalSwitch = IsAlwaysActiveAction(definition.ActionId);

                definitions.Add(definition);
                globalIndex[i] = _macroTable.Count;
                _macroTable.Add(definition);
                _availableMacroCount++;
            }

            var engine = new TriggerEngine
            {
                MatchRejected = OnMatchRejected,
                KeyUpWithoutDown = OnKeyUpWithoutDown,

                // 配置重载可能发生在"宏已被暂停"之后：新引擎必须继承当前开关状态。
                MacrosActive = _macrosActive,
            };
            engine.Reload(definitions);
            _compiledMacroCount += engine.Set.Count;

            foreach (string warning in engine.LastWarnings)
            {
                _compileWarnings.Add($"[{preset.Name}/{app.Name}] {warning}");
            }

            _appSets[app.Id] = new AppSetRuntime
            {
                Id = app.Id,
                Name = app.Name,
                Engine = engine,
                GlobalIndex = globalIndex,
            };

            if (app.IsDefault)
            {
                _defaultAppSetId ??= app.Id;
            }
            else
            {
                foreach (string match in app.Match)
                {
                    string process = PresetNormalizer.NormalizeProcessName(match);
                    if (process.Length > 0) _processIndex.TryAdd(process, app.Id);
                }
            }
        }

        _defaultAppSetId ??= preset.Apps.Count > 0 ? preset.Apps[0].Id : null;

        // 谁要"触发键松开"回调：在这里问插件（**不在钩子线程上**）。插件抛异常按"不要"处理 ——
        // 一个坏插件不该让配置加载失败，那正是"坏插件不拖垮引擎"这条边界的口径。
        ComputeHoldWanted();

        // 锁定有效性：换顶层预设或应用套被删掉之后，旧锁定必须自动失效（M2b 边界第一节）。
        if (_lockedAppSetId is not null && !_appSets.ContainsKey(_lockedAppSetId))
        {
            _log?.Event("APPSET_UNLOCK", $"手动锁定的应用套已不存在（{_lockedAppSetId}）：恢复自动切换");
            _lockedAppSetId = null;
        }

        _runtimeAppSetId = _lockedAppSetId ?? _defaultAppSetId ?? "";

        // 0.2.1：按键热路径预热。实测（4/4 实例）新实例启动后第一次按键要花 6–11 毫秒，
        // 其中 96% 落在"判定"段、GC 计数为 0 —— 那是判定路径的首次调用 JIT。
        // 这里趁加载配置的时机，用一套**临时对象**把同一批代码走一遍：不注入键、不触发动作、
        // 不碰真实引擎状态；把这段开销从"用户第一次按键"挪到"启动期"。
        if (!_hotPathWarmed)
        {
            _hotPathWarmed = true;
            WarmUpHotPath(_appSets.Values.FirstOrDefault()?.Engine.Set.Macros ?? Array.Empty<MacroDefinition>());
        }
    }

    /// <summary>
    /// 预热按键热路径（0.2.1）。
    ///
    /// 为什么用临时对象而不是真实引擎：真实引擎的按下集合/进度/延迟窗口是有状态的，
    /// 拿它做预热会污染用户的第一批按键。JIT 是按**方法**编译的，临时实例走的是同一份代码，
    /// 所以用哪份数据预热都一样。
    /// </summary>
    private void WarmUpHotPath(IReadOnlyList<MacroDefinition> macros)
    {
        try
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            // 三轮：第一轮把判定主干编译出来，后面两轮走到"已编译"的分支里（廉价）。
            for (int round = 0; round < 3; round++)
            {
                var probe = new TriggerEngine { MacrosActive = true };
                probe.Reload(macros);

                long now = MonotonicClock.NowMs + round;
                probe.OnKeyDown(KeyCatalog.VkLWin, now);
                probe.OnKeyDown(KeyCatalog.VkLControl, now + 1);
                probe.OnKeyDown(0x41, now + 2);              // 'A'
                probe.OnKeyUp(0x41);
                probe.OnKeyUp(KeyCatalog.VkLControl);
                probe.OnKeyUp(KeyCatalog.VkLWin);

                // 全按宏的结算路径（组合键那一类）
                probe.OnKeyDown(KeyCatalog.VkLShift, now + 3);
                probe.OnKeyDown(0x42, now + 4);              // 'B'
                probe.OnKeyUp(0x42);
                probe.OnKeyUp(KeyCatalog.VkLShift);
            }

            // leader 扣键 / 回放计划那条路径（真实使用里最常走，也最容易踩到未编译代码）
            for (int round = 0; round < 3; round++)
            {
                var hold = new Kmt.Core.Input.LeaderHoldSession();
                hold.Begin(0, new[] { KeyCatalog.VkLWin, KeyCatalog.VkLShift }, KeyCatalog.VkF23, 5000);
                hold.OnKey(0x43, isDown: true, continuesSequence: true, 1, out _, out _);
                hold.OnKey(0x43, isDown: false, continuesSequence: true, 2, out _, out _);
                hold.Cancel();
            }

            // 前台探测 + 应用套选择：这两段在钩子回调里发生在"判定"之前（A2 的分段把它们算进
            // 了"判定"段），实测 0.2.1 首版只预热了 TriggerEngine，第一次按键仍剩 4.7 ms —— 就是这里。
            for (int round = 0; round < 3; round++)
            {
                _foreground.TryGetCachedProcessName(out _);
                ActiveRuntime();
            }

            _log?.Event("WARMUP",
                $"按键热路径预热完成（{stopwatch.Elapsed.TotalMilliseconds:F1} ms）：判定 / 全按结算 / 扣键回放 / 前台与应用套");
        }
        catch (Exception ex)
        {
            // 预热失败不影响任何功能：最坏情况就是回到"第一次按键慢一下"。
            _log?.Warn("按键热路径预热失败（不影响功能）：" + ex.Message);
        }
    }

    /// <summary>
    /// 算出"哪些宏的动作需要触发键松开回调"（按全局宏下标）。
    /// 只在这里调用插件：配置重载是控制路径，插件再慢也只影响这一次加载。
    /// </summary>
    private void ComputeHoldWanted()
    {
        var wanted = new bool[_macroTable.Count];
        int count = 0;

        for (int i = 0; i < _macroTable.Count; i++)
        {
            MacroDefinition macro = _macroTable[i];
            IMacroAction? action = _catalog?.FindAction(macro.ActionId);
            if (action is not ITriggerReleaseAction aware) continue;

            try
            {
                if (!aware.WantsTriggerRelease(macro.Parameters)) continue;
            }
            catch (Exception ex)
            {
                _log?.Warn($"动作 {macro.ActionId} 的 WantsTriggerRelease 抛异常（按「不需要收尾」处理）：{ex.Message}");
                continue;
            }

            wanted[i] = true;
            count++;
        }

        _holdWanted = wanted;

        if (count > 0)
        {
            _log?.Event("HOLD_ACTIONS", $"{count} 条宏的动作声明了「按住」语义（触发键抬起时会收到收尾回调）");
        }
    }

    /// <summary>
    /// 把还按住的宏全部兜底收尾 —— 触发键的抬起没等到（睡眠/钩子失效）、或者配置要换表了。
    ///
    /// **必须在替换宏表之前调用**：收尾要用旧表里的动作与参数（<c>ReleaseNow</c> 是同步的，
    /// 这样就完全绕开了"队列里的收尾撞上配置重载"那个竞态）。
    /// 绝不能把按键留在按下状态：那是一个用户只能靠再按一次才能解开的卡键。
    /// </summary>
    private void ReleaseHeldTriggers(string reason)
    {
        int count = _holds.Drain(_holdDrain);
        if (count == 0) return;

        for (int i = 0; i < count; i++)
        {
            try
            {
                _executor?.ReleaseNow(_holdDrain[i]);
            }
            catch (Exception ex)
            {
                _log?.Error($"兜底收尾第 {i + 1} 条按住的动作失败（{reason}）", ex);
            }
        }

        _log?.Event("HOLD_RELEASED", $"{reason}：已兜底收尾 {count} 条按住的动作（不把按键留在按下状态）");
    }

    /// <summary>
    /// 按键路径上选引擎：**先看手动锁定，再用缓存的前台进程名查表，最后落到 default 套**。
    /// 只做字典查找与引用比较，不编译、不分配、不做 IO —— 这是"按键永远用最新应用套"
    /// 与"钩子线程零分配"能同时成立的关键。
    /// </summary>
    private AppSetRuntime? ActiveRuntime()
    {
        string? id = _lockedAppSetId;

        if (id is null)
        {
            if (_foreground.TryGetCachedProcessName(out string process))
            {
                _processIndex.TryGetValue(process, out id);
                id ??= _defaultAppSetId;      // 读到了名字但没命中任何专属套 → 落默认套
            }
            else
            {
                // 读不到前台（没有前台窗口，或这个 pid 还没进缓存）：沿用上一次的应用套。
                // 这里**不能**落默认套：那会让"切窗口瞬间的按键"用到别的应用套的宏。
                id = _runtimeAppSetId;
            }
        }

        id ??= _defaultAppSetId;
        if (id is null) return null;

        if (TrySwitchAppSet(id))
        {
            Volatile.Write(ref _appSetSwitchPending, 1);   // 日志/事件由非热路径补（这里不分配字符串）
        }

        return _appSets.TryGetValue(_runtimeAppSetId, out AppSetRuntime? runtime) ? runtime : null;
    }

    /// <summary>
    /// 切换生效的应用套（按键路径与轮询线程共用）。返回"是否真的换了"。
    ///
    /// 切换时必须清掉**上一个**引擎的按下状态：否则新套会继承旧套"按着不放"的残留（卡键的直接成因）。
    /// 这里只做引用比较与清空，不拼字符串、不写日志 —— 保证按键路径仍然零分配。
    /// </summary>
    private bool TrySwitchAppSet(string? id, string reason = "foreground")
    {
        if (id is null || string.Equals(id, _runtimeAppSetId, StringComparison.OrdinalIgnoreCase)) return false;
        if (!_appSets.ContainsKey(id)) return false;

        if (_appSets.TryGetValue(_runtimeAppSetId, out AppSetRuntime? previous))
        {
            previous.Engine.ResetInputState();
            _counters.OnStateResetByAppSetSwitch();   // S6：切套是正常现象，单独计数
        }

        _appSetSwitchFromId = _runtimeAppSetId;
        _appSetSwitchToId = id;
        _appSetSwitchReason = reason;
        _runtimeAppSetId = id;
        return true;
    }

    /// <summary>
    /// 前台进程轮询（定时器线程）。
    ///
    /// 关键：它不只记前台，还要**同步应用套** —— 否则状态条与日志会和按键路径看到的判定不一致
    /// （实测：启动时前台是 CADAPP、已命中专属应用套，日志却仍写 default）。
    /// </summary>
    private void PollForeground()
    {
        string? name = _foreground.Poll();
        bool foregroundChanged = !string.Equals(name, _lastForegroundProcess, StringComparison.OrdinalIgnoreCase);
        _lastForegroundProcess = name;

        // 先按新前台解析并切换应用套，再写日志 —— 这样同一条日志里的"当前应用套"才是真的当前。
        string? target;
        if (_lockedAppSetId is not null)
        {
            target = _lockedAppSetId;
        }
        else if (name is null)
        {
            // 读不到前台窗口（切窗口/全屏过渡时实测会持续约 200 毫秒）：**保持当前应用套**。
            // 回退 default 会让应用套跟着抖，正好落在抖动窗口内的按键会用错宏。
            target = _runtimeAppSetId;
        }
        else
        {
            _processIndex.TryGetValue(name, out target);
            target ??= _defaultAppSetId;
        }

        if (TrySwitchAppSet(target))
        {
            Volatile.Write(ref _appSetSwitchPending, 1);
        }
        FlushAppSetSwitchLog();

        if (foregroundChanged)
        {
            _log?.Event("FOREGROUND_CHANGED",
                $"前台进程 {name ?? "(无：保持当前应用套)"}；顶层预设 {ActivePreset?.Name ?? "(无)"}；当前应用套 {ActiveAppSetName}" +
                (_lockedAppSetId is null ? "" : "（手动锁定）"));

            PublishForegroundChanged(name);
        }
    }

    /// <summary>把热路径上记下的"应用套切换"补成一条日志与一个事件（开关被切得很勤时限制日志条数）。</summary>
    private void FlushAppSetSwitchLog()
    {
        if (Interlocked.Exchange(ref _appSetSwitchPending, 0) == 0) return;

        if (Interlocked.Decrement(ref _appSetSwitchLogBudget) >= 0)
        {
            // 这条从钩子线程过来（按键处理里顺路补日志）：只入诊断环，落盘交给状态线程。
            QueueDiagnostic($"当前应用套切换为「{ActiveAppSetName}」（前台 {_lastForegroundProcess ?? "(未知)"}）");
        }

        PublishAppSetSwitched(_appSetSwitchFromId, _appSetSwitchToId);
    }

    /// <summary>钩子线程上的按键处理：只做判定与计数，不执行动作、不做 IO。</summary>
    /// <param name="virtualKey">映射后的虚拟键码。</param>
    /// <param name="isDown">按下还是抬起。</param>
    /// <param name="segments">
    /// A2 分段时刻：本方法在同一帧里填判定 / 入队 / 回放三段，慢回调时随事件落盘，
    /// 这样"426 ms 是哪一段"才有答案。
    /// </param>
    private bool OnKeyEvent(int virtualKey, bool isDown, ref CallbackSegments segments)
    {
        // L5：时刻由输入层取一次带下来；取不到才自己取。
        long now = segments.NowMs != 0 ? segments.NowMs : MonotonicClock.NowMs;

        // 录制优先于一切：录制期间不判定任何宏，所有按键都被吞掉。
        // 这一条是"能录出 win+Lshift+copilot+…"的前提 —— 不吞的话系统会先弹出 Copilot/搜索。
        HotkeyRecordingSession? recording = Volatile.Read(ref _recording);
        if (recording is { IsActive: true })
        {
            bool swallow = recording.OnKey(virtualKey, isDown, now,
                out HotkeyRecordingEnd? ended, out int[]? keys);

            if (ended is { } reason)
            {
                Volatile.Write(ref _recording, null);

                // 拼字符串与发事件都不在钩子线程上做（钩子回调必须零分配、不做 IO）。
                // 这里只拷一次数组，且一段录制只发生一次。
                int[] snapshot = keys ?? Array.Empty<int>();
                ThreadPool.QueueUserWorkItem(_ => PublishHotkeyRecorded(reason, snapshot));
            }

            return swallow;
        }

        AppSetRuntime? runtime = ActiveRuntime();
        if (runtime is null) return false;

        if (isDown) return OnLeaderAwareKeyDown(runtime, virtualKey, ref segments);

        // 顺序宏的结算：完成匹配但被扣住的那些，在修饰键放开 / 全部键放开时按**最长优先**命中。
        // 必须在这里做 —— 它等的就是"修饰键放开"这一刻。
        TriggerDecision settled = runtime.Engine.OnKeyUp(virtualKey);
        segments.Judged = MonotonicClock.RawTicks;
        FlushAppSetSwitchLog();

        if (settled.Fired)
        {
            // 这些键被宏用掉了：延迟窗口不能再把它们还给系统。
            _leaderHold.EndMatched();
            _counters.OnTriggerFired();

            int settledGlobal = settled.MacroIndex >= 0 && settled.MacroIndex < runtime.GlobalIndex.Length
                ? runtime.GlobalIndex[settled.MacroIndex]
                : -1;

            if (_logTriggers) RecordTrigger(settledGlobal, virtualKey);
            if (settledGlobal >= 0)
            {
                _executor?.Enqueue(settledGlobal);
                segments.Enqueued = MonotonicClock.RawTicks;
            }

            return true;   // 抬起也吞掉：按下时已经吞了，保持一致
        }

        // 按住中的宏：触发键（组合键里任意一个）抬起 → 让动作收尾，把按住的东西放开。
        // 这个抬起也一并吞掉：按下被吞了、抬起却放给系统的话，系统会收到一个"没有按下过的抬起"。
        // 注意只影响登记过的按住宏，其它宏的抬起照旧放行。
        bool holdSwallowUp = false;
        while (_holds.TryEnd(virtualKey, out int heldMacro, out bool swallowUp))
        {
            holdSwallowUp |= swallowUp;
            _executor?.EnqueueRelease(heldMacro);
            segments.Enqueued = MonotonicClock.RawTicks;
        }

        // 延迟窗口内的释放事件同样扣住（回放计划会把已经松开的键补上 up）。
        if (_leaderHold.IsActive)
        {
            _leaderHold.OnKey(virtualKey, isDown: false, continuesSequence: true, now,
                out LeaderHoldEnd end, out LeaderReplayPlan? plan);
            if (plan is not null)
            {
                ReplayLeaderHold(plan);
                segments.Replay = MonotonicClock.RawTicks;
            }
            if (end == LeaderHoldEnd.Replayed) FlushAppSetSwitchLog();
            return true;
        }

        return holdSwallowUp;
    }

    /// <summary>
    /// 按下事件：先判定（唯一的判定入口），再让 leader 延迟窗口决定扣还是放。
    ///
    /// 窗口的三条出口（使用者定义的规则）：
    ///  · 宏命中（<c>Fired</c>）→ 扣住的按键全部丢弃，执行宏；
    ///  · 这个键已经不可能是任何候选序列的后续 → 立刻回放（把扣住的按键还给系统）；
    ///  · 全部松开 / 超过时限 → 回放（所以"按一下 Copilot 再松开"仍然弹出 Copilot 原生功能）。
    /// </summary>
    private bool OnLeaderAwareKeyDown(AppSetRuntime runtime, int virtualKey, ref CallbackSegments segments)
    {
        // L5：时刻由输入层带下来，不再自己取一次。
        long now = segments.NowMs != 0 ? segments.NowMs : MonotonicClock.NowMs;
        TriggerDecision decision = runtime.Engine.OnKeyDown(virtualKey, now);
        segments.Judged = MonotonicClock.RawTicks;
        FlushAppSetSwitchLog();

        bool holdSwallow = false;

        if (_leaderHold.IsActive)
        {
            holdSwallow = _leaderHold.OnKey(virtualKey, isDown: true, decision.LeaderSwallow, now,
                out LeaderHoldEnd end, out LeaderReplayPlan? plan);

            if (plan is not null)
            {
                ReplayLeaderHold(plan);
                segments.Replay = MonotonicClock.RawTicks;
            }
            if (end == LeaderHoldEnd.Replayed) holdSwallow = false;   // 这个键放行给系统
        }
        else if (decision.LeaderSwallow && !KeyCatalog.IsPlainModifier(virtualKey) && _input?.AllowSwallow == true)
        {
            // 具体键（Copilot/F23）：按下就先扣住，看后续是走宏还是还给系统。
            _leaderHold.Begin(now, runtime.Engine.SnapshotPressed(), virtualKey);
            holdSwallow = true;

            if (_logTriggers)
            {
                // L3：只写数字，文案由状态线程拼（这里原来要拼 3 段字符串 + 一次 Select）。
                QueueLeaderHoldDiagnostic(virtualKey, decision.Fired);
            }
        }

        if (decision.HeldForLonger && _logTriggers)
        {
            // 诊断：这条宏已经满足，但还有更长的候选活着，于是先扣住等放开修饰键。
            // 没有这行日志，"按了没反应"与"正在等更长候选"从外面看是一回事。
            int heldGlobal = decision.HeldMacroIndex >= 0 && decision.HeldMacroIndex < runtime.GlobalIndex.Length
                ? runtime.GlobalIndex[decision.HeldMacroIndex]
                : -1;

            QueueHeldForLongerDiagnostic(virtualKey, heldGlobal);
        }

        if (decision.Fired)
        {
            // 命中：窗口里扣下的按键全部丢弃（不还给系统），计数器与动作走原有路径。
            _leaderHold.EndMatched();
            _counters.OnTriggerFired();

            int global = decision.MacroIndex >= 0 && decision.MacroIndex < runtime.GlobalIndex.Length
                ? runtime.GlobalIndex[decision.MacroIndex]
                : -1;

            if (_logTriggers) RecordTrigger(global, virtualKey);

            if (global >= 0)
            {
                // "按住"类动作：登记这次按住，等触发键抬起时收尾。
                // 已经在按住时**不再执行**：按住不放时系统会重复发按下，那不是新的一次触发
                // （重复执行对"按住穿透"没有意义，还会在日志里刷屏）。
                //
                // swallowUps 必须与**实际**发生的事一致，而不是与"我们请求的"一致：吞键总闸在输入层
                // （--allow-swallow），关着时请求了也不会吞。记错方向会得到不对称的结果 ——
                // 要么系统收到一个"没有按下过的抬起"，要么留下一个"抬不起来的键"。
                bool swallowing = _input?.AllowSwallow == true;
                bool holdWanted = global < _holdWanted.Length && _holdWanted[global];
                bool began = holdWanted && _holds.TryBegin(global, TriggerKeysOf(global), swallowing);

                if (!holdWanted || began)
                {
                    _executor?.Enqueue(global);
                    segments.Enqueued = MonotonicClock.RawTicks;
                }

                // 声明了按住、但没开吞键：改键不会按预期工作（系统会同时看到原键与映射键），
                // 而这在用户那边只表现为"按了没用" —— 所以留一条明确的、只写一次的警告。
                if (holdWanted && !swallowing && !_warnedHoldWithoutSwallow)
                {
                    _warnedHoldWithoutSwallow = true;
                    QueueDiagnostic("有宏声明了「按住穿透」，但本次没开吞键（--allow-swallow）：原按键不会被拦下，" +
                                    "系统会同时看到原键与映射键 —— 改键（例如 Ralt→Rctrl）不会正常工作。");
                }
            }

            return true;
        }

        return decision.Swallow || holdSwallow;
    }

    /// <summary>这条宏编译后的全部触发键（松开时按它匹配）。取不到就返回空集合：那样谁也抬不开它。</summary>
    private int[] TriggerKeysOf(int globalMacroIndex) =>
        globalMacroIndex >= 0 && globalMacroIndex < _macroTable.Count
            ? _macroTable[globalMacroIndex].Trigger?.AllKeys ?? Array.Empty<int>()
            : Array.Empty<int>();

    /// <summary>
    /// 把延迟窗口扣住的按键还给系统（两趟：先补缺的按下，再补已松开的释放）。
    /// 这里跑在钩子线程上：拼字符串可以（回放是用户节奏的事件），但**不写日志** —— 只入诊断环。
    /// </summary>
    private void ReplayLeaderHold(LeaderReplayPlan plan)
    {
        // L1（0.2.0）：只把计划排进输入线程的待办，**不在钩子回调里注入**。
        // SendInput 是内核往返，而且注入事件还要再走一遍我们自己的钩子链 —— 实测贴着回放的
        // 两次慢回调是 11.8 / 12.2 毫秒，历史最高一次 426 毫秒。
        _input?.QueueReplay(plan.MissingDowns, plan.ReleasedUps);

        if (_logTriggers)
        {
            // L3：只记数字（补按下的键 + 补松开的个数），文案在排空时拼。
            QueueReplayDiagnostic(plan.MissingDowns, plan.ReleasedUps);
        }
    }

    /// <summary>
    /// 上报一段录制的结论（在非钩子线程上调用：会拼字符串、发 IPC 事件）。
    /// </summary>
    private void PublishHotkeyRecorded(HotkeyRecordingEnd reason, int[] keys)
    {
        bool completed = reason == HotkeyRecordingEnd.Completed;
        string text = completed ? HotkeyText.Compose(keys) : "";
        string reasonText = reason switch
        {
            HotkeyRecordingEnd.Completed => HotkeyRecordingReasons.Completed,
            HotkeyRecordingEnd.Cancelled => HotkeyRecordingReasons.Cancelled,
            HotkeyRecordingEnd.TimedOut => HotkeyRecordingReasons.TimedOut,
            _ => HotkeyRecordingReasons.ModifiersOnly,
        };

        string human = reason switch
        {
            HotkeyRecordingEnd.Completed => $"录到热键「{text}」",
            HotkeyRecordingEnd.Cancelled => "录制已取消（Esc）",
            HotkeyRecordingEnd.TimedOut => "录制超时结束（没有按下任何键）",
            _ => "只按了修饰键，这不是一段可用的热键（还差一个可触发的普通键）",
        };

        _log?.Event("HOTKEY_RECORDED", human);

        // keys 用**与 text 完全同一份规范化结果**（修饰键在前、普通键按按下顺序、保留重复）。
        // 之前这里报的是原始按下顺序，界面上就是"提示行一串键、文本框另一串键"——两边对不上。
        var keyNames = new List<string>(keys.Length);
        foreach (int key in HotkeyText.ArrangeKeys(keys)) keyNames.Add(KeyCatalog.Format(key));

        _ipc?.Publish(IpcEventKinds.HotkeyRecorded,
            $"{{\"reason\":{JsonSerializer.Serialize(reasonText)}," +
            $"\"text\":{JsonSerializer.Serialize(text)}," +
            $"\"keys\":{JsonSerializer.Serialize(keyNames)}," +
            $"\"message\":{JsonSerializer.Serialize(human)}}}");
    }

    /// <summary>
    /// 超时检查（由状态写入的周期线程调用）。
    /// 没有它，界面一旦崩掉/断开，键盘就会被一段永远不结束的录制一直吃掉。
    /// </summary>
    private void TickHotkeyRecording()
    {
        HotkeyRecordingSession? recording = Volatile.Read(ref _recording);
        if (recording is null || !recording.IsActive) return;

        if (recording.Tick(MonotonicClock.NowMs) is { } reason)
        {
            Volatile.Write(ref _recording, null);
            PublishHotkeyRecorded(reason, Array.Empty<int>());
        }
    }

    /// <summary>
    /// 钩子线程上调用：只写预分配的环形缓冲，不分配内存、不做 IO。
    /// 早先的实现直接在回调里拼日志字符串，压测中把回调尾部推到了 26 毫秒 —— 违反了"回调零分配"的设计约定。
    /// </summary>
    private void RecordTrigger(int macroIndex, int virtualKey)
    {
        long head = _triggerRingHead;
        if (head - Volatile.Read(ref _triggerRingTail) >= TriggerRingSize)
        {
            // 记录线程跟不上：丢弃（计数才是权威，日志只是给人看的证据）。
            Interlocked.Increment(ref _triggerRingDrops);
            return;
        }

        int slot = (int)(head & TriggerRingMask);
        _triggerRingMacro[slot] = macroIndex;
        _triggerRingKey[slot] = virtualKey;

        // L4（0.2.0）：存**单调毫秒**而不是 DateTime.Now.Ticks。
        // 0.1.5 在钩子回调里取本地区墙钟（时区换算 + 系统时间读取），而这里只需要一个
        // "能换算回时间戳"的差值；换算放到排空日志的线程上做（那里本来就在拼字符串）。
        _triggerRingTime[slot] = MonotonicClock.NowMs;
        Volatile.Write(ref _triggerRingHead, head + 1);
    }

    // ---------------- 钩子线程诊断：只入队，**不在回调里写日志** ----------------
    //
    // 背景（2026-09-23 复盘）：真机日志里 2026-09-17 19:43:29 那行"回调耗时偏高：10271 微秒"，
    // 时间点正好落在钩子诊断（HOOK_DIAG）那一行写完之后 —— 也就是说那 10 毫秒是**在钩子回调里写日志**
    // 造成的（日志锁 + 缓冲写满时的真实文件写入）。契约写得很清楚：回调零分配、不做 IO；
    // 而系统对低级钩子的容忍度只有几百毫秒，几次这样的尾巴叠起来就可能被静默摘钩。
    //
    // 做法与触发环形缓冲同源：诊断信息只写进预分配的环（一个数组 + 一个游标），
    // 由状态线程（引擎里唯一的周期线程）排空并真正写日志。
    private const int DiagnosticRingSize = 64;
    private const int DiagnosticRingMask = DiagnosticRingSize - 1;
    private readonly string?[] _diagnosticMessage = new string?[DiagnosticRingSize];

    /// <summary>
    /// 诊断环的**数字形态**（L3，0.2.0）。0.1.5 往里塞拼好的字符串：环是预分配的，字符串不是 ——
    /// 于是在 leader 扣键、回放、脏抬起这些热路径上仍然每键分配几次。
    /// 现在这些路径只写 kind + 两个 int + 时刻（外加一小段按槽预分配的键码），
    /// 文案由状态线程在 HOOK_DIAG 落盘时拼。
    /// </summary>
    private readonly int[] _diagKind = new int[DiagnosticRingSize];
    private readonly int[] _diagA = new int[DiagnosticRingSize];
    private readonly int[] _diagB = new int[DiagnosticRingSize];
    private readonly long[] _diagTimeMs = new long[DiagnosticRingSize];
    private const int MaxDiagKeys = 8;
    private readonly int[][] _diagKeys = CreateDiagKeySlots();
    private readonly int[] _diagKeyCount = new int[DiagnosticRingSize];

    private static int[][] CreateDiagKeySlots()
    {
        var slots = new int[DiagnosticRingSize][];
        for (int i = 0; i < slots.Length; i++) slots[i] = new int[MaxDiagKeys];
        return slots;
    }

    private long _diagnosticHead;
    private long _diagnosticTail;
    private long _diagnosticDrops;

    /// <summary>
    /// 记一条钩子线程诊断（**不做 IO**）。只在钩子线程与偶发的重载路径上调用。
    ///
    /// 注意：消息字符串本身是在调用方拼好的（一次小分配）。真正致命的是文件 IO，
    /// 这里换取的是"回调里一个字节都不落盘"；诊断本身都是用户节奏的事件，分配开销可忽略。
    /// **热路径不要用这个重载** —— 用下面那几个数字形态的（L3）。
    /// </summary>
    private void QueueDiagnostic(string message)
    {
        long head = _diagnosticHead;
        if (head - _diagnosticTail >= DiagnosticRingSize)
        {
            Interlocked.Increment(ref _diagnosticDrops);
            return;
        }

        int slot = (int)(head & DiagnosticRingMask);
        _diagKind[slot] = 0;   // 0 = 字符串形态
        _diagnosticMessage[slot] = message;
        Volatile.Write(ref _diagnosticHead, head + 1);
    }

    /// <summary>诊断种类（L3）：数字形态的条目，文案在排空时按种类拼。</summary>
    private enum DiagKind
    {
        String = 0,
        LeaderHold = 1,
        HeldForLonger = 2,
        ReplayLeaderHold = 3,
        KeyUpWithoutDown = 4,
    }

    /// <summary>预留一个数字形态的诊断槽位；环满返回 false（丢弃并技术）。</summary>
    private bool TryReserveDiag(DiagKind kind, out int slot)
    {
        long head = _diagnosticHead;
        if (head - _diagnosticTail >= DiagnosticRingSize)
        {
            Interlocked.Increment(ref _diagnosticDrops);
            slot = -1;
            return false;
        }

        slot = (int)(head & DiagnosticRingMask);
        _diagKind[slot] = (int)kind;
        _diagnosticMessage[slot] = null;
        return true;
    }

    /// <summary>提交刚填好的数字形态槽位（写 head 之后，读取方才能看到）。</summary>
    private void CommitDiag(int slot) => Volatile.Write(ref _diagnosticHead, _diagnosticHead + 1);

    /// <summary>leader 扣键（L3）：键码 + 是否已命中 + 当时扣住的组合。</summary>
    private void QueueLeaderHoldDiagnostic(int virtualKey, bool fired)
    {
        if (!TryReserveDiag(DiagKind.LeaderHold, out int slot)) return;

        _diagA[slot] = virtualKey;
        _diagB[slot] = fired ? 1 : 0;
        _diagTimeMs[slot] = MonotonicClock.NowMs;

        IReadOnlyList<int> keys = _leaderHold.Keys;
        int count = Math.Min(keys.Count, MaxDiagKeys);
        int[] buffer = _diagKeys[slot];
        for (int i = 0; i < count; i++) buffer[i] = keys[i];
        _diagKeyCount[slot] = count;

        CommitDiag(slot);
    }

    /// <summary>已满足但被更长的候选扣住（L3）：键码 + 宏全局下标。</summary>
    private void QueueHeldForLongerDiagnostic(int virtualKey, int globalMacroIndex)
    {
        if (!TryReserveDiag(DiagKind.HeldForLonger, out int slot)) return;

        _diagA[slot] = virtualKey;
        _diagB[slot] = globalMacroIndex;
        _diagTimeMs[slot] = MonotonicClock.NowMs;
        _diagKeyCount[slot] = 0;

        CommitDiag(slot);
    }

    /// <summary>脏抬起（L3）：键码。</summary>
    private void QueueKeyUpWithoutDownDiagnostic(int virtualKey)
    {
        if (!TryReserveDiag(DiagKind.KeyUpWithoutDown, out int slot)) return;

        _diagA[slot] = virtualKey;
        _diagTimeMs[slot] = MonotonicClock.NowMs;
        _diagKeyCount[slot] = 0;

        CommitDiag(slot);
    }

    /// <summary>回放（L3）：补按下的键写进槽位键表，补松开的键数记在 B 里。</summary>
    private void QueueReplayDiagnostic(IReadOnlyList<int> missingDowns, IReadOnlyList<int> releasedUps)
    {
        if (!TryReserveDiag(DiagKind.ReplayLeaderHold, out int slot)) return;

        int count = Math.Min(missingDowns.Count, MaxDiagKeys);
        int[] buffer = _diagKeys[slot];
        for (int i = 0; i < count; i++) buffer[i] = missingDowns[i];

        _diagKeyCount[slot] = count;
        _diagA[slot] = releasedUps.Count;
        _diagTimeMs[slot] = MonotonicClock.NowMs;

        CommitDiag(slot);
    }

    /// <summary>状态线程上调用：把钩子线程攒下的诊断写进日志。</summary>
    private void DrainDiagnosticLog()
    {
        if (_log is null) return;

        long tail = _diagnosticTail;
        long head = Volatile.Read(ref _diagnosticHead);

        while (tail < head)
        {
            int slot = (int)(tail & DiagnosticRingMask);
            string text = _diagKind[slot] == 0 ? (_diagnosticMessage[slot] ?? "") : DescribeDiag(slot);

            _log.Event("HOOK_DIAG", text);
            _diagnosticMessage[slot] = null;
            _diagKind[slot] = 0;
            tail++;
        }

        Volatile.Write(ref _diagnosticTail, tail);

        long drops = Interlocked.Exchange(ref _diagnosticDrops, 0);
        if (drops > 0) _log.Warn($"钩子诊断日志被丢弃 {drops} 条（状态线程跟不上；计数不受影响）");
    }

    /// <summary>把数字形态的诊断槽位还原成一句话（只在状态线程上调用，允许分配）。</summary>
    private string DescribeDiag(int slot)
    {
        switch ((DiagKind)_diagKind[slot])
        {
            case DiagKind.LeaderHold:
            {
                int count = _diagKeyCount[slot];
                var keys = new string[count];
                for (int i = 0; i < count; i++) keys[i] = KeyCatalog.Format(_diagKeys[slot][i]);
                string state = _diagB[slot] == 1 ? "已命中" : "等后续按键";
                return $"扣住 {KeyCatalog.Format(_diagA[slot])}（组合 [{string.Join("+", keys)}]）" +
                       $"：{state}；{LeaderHoldSession.DefaultTimeoutMs / 1000} 秒内无后续则回放";
            }

            case DiagKind.HeldForLonger:
            {
                int global = _diagB[slot];
                string name = global >= 0 && global < _macroTable.Count ? _macroTable[global].Name : "?";
                return $"已扣住 {KeyCatalog.Format(_diagA[slot])}：宏「{name}」已满足，但还有更长的候选，" +
                       "等放开修饰键后按最长结算";
            }

            case DiagKind.ReplayLeaderHold:
            {
                int count = _diagKeyCount[slot];
                var downs = new string[count];
                for (int i = 0; i < count; i++) downs[i] = KeyCatalog.Format(_diagKeys[slot][i]);
                return $"没走成宏，把扣住的按键还给系统：补按下 [{string.Join("+", downs)}]，补松开 {_diagA[slot]} 个";
            }

            case DiagKind.KeyUpWithoutDown:
                return $"收到未按下按键的释放事件：{KeyCatalog.Format(_diagA[slot])}（键码 {_diagA[slot]}）";

            default:
                return "";
        }
    }

    /// <summary>日志线程上调用：把环形缓冲里的触发记录格式化后写日志。</summary>
    private void DrainTriggerLog()
    {
        if (_log is null) return;

        long tail = _triggerRingTail;
        long head = Volatile.Read(ref _triggerRingHead);
        var macros = _macroTable;

        while (tail < head)
        {
            int slot = (int)(tail & TriggerRingMask);
            int macroIndex = _triggerRingMacro[slot];
            string name = macroIndex >= 0 && macroIndex < macros.Count ? macros[macroIndex].Name : "?";

            // L4：环里存的是单调毫秒，换算回墙钟在这里做（这一线程本来就在拼字符串）。
            DateTimeOffset at = _startedAt.AddMilliseconds(_triggerRingTime[slot] - _startedMonoMs);
            string when = at.ToLocalTime().ToString("HH:mm:ss.fff");
            _log.Event("TRIGGER", $"宏「{name}」被触发（键码 {_triggerRingKey[slot]}，{when}）");

            // 触发事件只在**这里**发布：由触发环形缓冲的消费端做，钩子回调里一个字节都不碰 IPC
            // （回调仍然只写预分配数组，这是 M1 用 26ms 回调尾巴换来的教训）。
            _ipc?.Publish(IpcEventKinds.Trigger,
                $"{{\"macroIndex\":{macroIndex},\"macroName\":{JsonSerializer.Serialize(name)}," +
                $"\"key\":{_triggerRingKey[slot]},\"at\":{at.LocalDateTime.Ticks}}}");

            tail++;
        }

        Volatile.Write(ref _triggerRingTail, tail);

        long drops = Interlocked.Exchange(ref _triggerRingDrops, 0);
        if (drops > 0) _log.Warn($"触发日志被丢弃 {drops} 条（记录线程跟不上触发速度；触发计数不受影响）");
    }

    /// <summary>触发键已按下但严格匹配被额外按键破坏：说明按下集合被污染，这是漏触发的直接成因。</summary>
    private void OnMatchRejected(int macroIndex, string reason)
    {
        _counters.OnMatchRejected();
        if (Interlocked.Decrement(ref _matchRejectLogBudget) >= 0)
        {
            // 这条路径从钩子回调里进来：只入诊断环，写日志交给状态线程（见 QueueDiagnostic）。
            QueueDiagnostic("触发被按下集合污染而放弃：" + reason);
        }
    }

    /// <summary>收到了没有对应按下的释放事件：事件流失去同步，按下的键可能残留。</summary>
    private void OnKeyUpWithoutDown(int virtualKey)
    {
        _counters.OnKeyUpWithoutDown();
        if (Interlocked.Decrement(ref _keyUpWithoutDownLogBudget) >= 0)
        {
            QueueKeyUpWithoutDownDiagnostic(virtualKey);   // L3：数字形态，文案在排空时拼
        }
    }

    private void OnInputStateInvalidated(string reason)
    {
        // 钩子重装/睡眠恢复之后，**所有**应用套的按下状态都不可信：逐个清空，
        // 否则切回某个套时会继承"按着不放"的残留（卡键的直接成因）。
        foreach (AppSetRuntime runtime in _appSets.Values) runtime.Engine.ResetInputState();

        // 延迟窗口也作废：它记的"哪些键还按着"同样不可信，继续扣键会变成扣着不放。
        _leaderHold.Cancel();

        // 按住中的宏同样要收尾：抬起事件已经不可信了，注入的"按住"再等下去就是卡键。
        // 不在这里同步做（本方法可能是钩子线程调用的，而收尾要执行插件代码）→ 交给线程池。
        if (_holds.Count > 0) ThreadPool.QueueUserWorkItem(_ => ReleaseHeldTriggers("输入状态失效"));

        _counters.OnStateResetByInvalidation();   // S6：这条才是异常信号（钩子重装 / 桌面回来）
        _log?.Event("STATE_RESET", "输入状态已清空：" + reason);
    }

    private void OnHookInstalled(string reason, HookInstallReason kind)
    {
        // S1（0.2.0）：只有"被系统摘除后自愈"才算恢复。
        // 0.1.5 这里是 `if (reason == "启动") return;` —— 计划内重装（桌面回来、系统恢复、
        // 手动请求、首装重试）全都被写成 HOOK_RECOVERED、发 IPC、还弹一次托盘气泡，
        // 实测 150 场里约 300 次误报（约每 3.6 小时一次"钩子又被摘了"）。
        if (kind != HookInstallReason.WatchedDrop) return;

        _log?.Event("HOOK_RECOVERED", "钩子已重新安装：" + reason);
        HookReinstalled?.Invoke(reason);

        // 把"钩子被摘除又救回来"变成 IPC 事件流里的一等事件（界面据此提示）。
        // reason 字段保留（契约只增不改），新增 kind 便于客户端区分来源。
        _ipc?.Publish(IpcEventKinds.HookReinstalled,
            $"{{\"reason\":{JsonSerializer.Serialize(reason)}," +
            $"\"kind\":\"watchedDrop\"," +
            $"\"installs\":{_counters.HookInstalls},\"reinstalls\":{_counters.HookReinstalls}}}");
    }

    /// <summary>
    /// 回调耗时偏高。**注意：这个方法是在钩子线程上被调用的**（见 InputHost.HookCallback 的 finally）。
    ///
    /// 所以这里不能直接发布事件：发布要拼 JSON、解析 JsonDocument，全是分配 —— M1 那次 26 毫秒的回调尾巴
    /// 就是在回调里拼字符串造成的。慢回调本来就极罕见，丢给线程池，钩子线程只做一次入队。
    /// </summary>
    private void OnSlowCallback(SlowCallbackInfo info)
    {
        IpcPipeServer? ipc = _ipc;
        EngineLog? logger = _log;

        // 与上面同理：这条路径也在钩子线程上，**日志也一并挪走**。
        // 实测教训：回调里写日志把回调耗时顶到 10271 微秒（2026-09-17 19:43 真机日志）——
        // 而低级钩子的容忍度只有几百毫秒，这种尾巴正是"钩子被静默摘除"的成因之一。
        ThreadPool.QueueUserWorkItem(_ =>
        {
            // A2：把"整段慢"拆成四段落盘。没发生的那一段不出现在文案里，避免误导。
            string breakdown = DescribeSegments(info.Segments);

            logger?.Warn(
                $"回调耗时偏高：{info.Micros:F0} 微秒（阈值 {info.ThresholdMicros} 微秒）" +
                $"· 分段 {breakdown}" +
                $"· GC Gen0/1/2 = {info.Gen0Collections}/{info.Gen1Collections}/{info.Gen2Collections}");

            ipc?.Publish(IpcEventKinds.SlowCallback,
                $"{{\"micros\":{info.Micros.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}," +
                $"\"thresholdMicros\":{info.ThresholdMicros}," +
                $"\"segments\":{DescribeSegmentsJson(info.Segments)}," +
                $"\"gen0\":{info.Gen0Collections},\"gen1\":{info.Gen1Collections},\"gen2\":{info.Gen2Collections}}}");
        });
    }

    /// <summary>把分段时刻换算成"各段多少微秒"的人类可读文案。</summary>
    private static string DescribeSegments(CallbackSegments s)
    {
        if (s.Mapped == 0) return "（键码解码段未记录）";

        var parts = new List<string>(4)
        {
            $"解码 {MonotonicClock.TicksToMicroseconds(s.Mapped - s.Entry):F0}",
        };

        if (s.HasJudged) parts.Add($"判定 {MonotonicClock.TicksToMicroseconds(s.Judged - s.Mapped):F0}");
        if (s.HasEnqueued)
        {
            long from = s.HasJudged ? s.Judged : s.Mapped;
            parts.Add($"入队 {MonotonicClock.TicksToMicroseconds(s.Enqueued - from):F0}");
        }
        if (s.HasReplay)
        {
            long from = s.HasEnqueued ? s.Enqueued : (s.HasJudged ? s.Judged : s.Mapped);
            parts.Add($"回放 {MonotonicClock.TicksToMicroseconds(s.Replay - from):F0}");
        }

        return string.Join(" / ", parts) + " 微秒";
    }

    /// <summary>同一批分段数据的 JSON 形状（字段只增不改：0.1.5 的 micros/thresholdMicros 保持原样）。</summary>
    private static string DescribeSegmentsJson(CallbackSegments s)
    {
        long decode = s.Mapped != 0 ? s.Mapped - s.Entry : 0;
        long judge = s.HasJudged ? s.Judged - (s.Mapped != 0 ? s.Mapped : s.Judged) : 0;
        long enqueueFrom = s.HasJudged ? s.Judged : s.Mapped;
        long enqueue = s.HasEnqueued ? s.Enqueued - enqueueFrom : 0;
        long replayFrom = s.HasEnqueued ? s.Enqueued : (s.HasJudged ? s.Judged : s.Mapped);
        long replay = s.HasReplay ? s.Replay - replayFrom : 0;

        return "{\"decodeMicros\":" + MicrosJson(decode) +
               ",\"judgeMicros\":" + MicrosJson(judge) +
               ",\"enqueueMicros\":" + MicrosJson(enqueue) +
               ",\"replayMicros\":" + MicrosJson(replay) + "}";
    }

    private static string MicrosJson(long ticks) =>
        MonotonicClock.TicksToMicroseconds(ticks).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);

    public StatusSnapshot Snapshot()
    {
        long now = MonotonicClock.NowMs;
        var counters = _counters.Snapshot(
            DateTimeOffset.Now - _startedAt,
            _input?.LastHookEventMs ?? -1,
            _input?.LastRawInputMs ?? -1,
            now);

        StatusSnapshot snapshot = StatusSnapshot.FromCounters(
            _options.Profile,
            typeof(EngineHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            _startedAt,
            counters,
            ProcessMetrics.Sample(),
            _log?.QueuedBytes ?? 0,
            _log?.DroppedMessages ?? 0,
            _input?.IsHookInstalled ?? false,
            _store?.EngineConfigPath ?? "",
            _config?.SourcePath,
            _config?.MigratedFromLegacy ?? false,
            ConfigHealthy,
            _config?.Error,
            _availableMacroCount,
            _compiledMacroCount,
            _compileWarnings,
            _options.AcceptInjectedInput,
            _options.AllowSwallow,
            _lastError ?? _input?.LastError);

        // IPC 相关字段单独填：它们不属于"计数快照"，而是服务端的即时状态。
        snapshot.NoHook = _options.NoHook;
        snapshot.IpcConnections = _ipc?.ActiveConnections ?? 0;
        snapshot.IpcSubscribers = _ipc?.SubscriberCount ?? 0;
        snapshot.IpcErrors = _ipc?.Errors ?? 0;
        snapshot.MacrosActive = _macrosActive;

        // v3 两层模型 + 前台探测的即时状态（状态条与验收判读都读它）。
        PresetEntry? preset = ActivePreset;
        snapshot.ActivePresetId = preset?.Id ?? "";
        snapshot.ActivePresetName = preset?.Name ?? "";
        snapshot.ActiveAppSetId = _runtimeAppSetId;
        snapshot.ActiveAppSetName = ActiveAppSetName;
        snapshot.AppSetLocked = _lockedAppSetId is not null;
        snapshot.ForegroundProcess = _lastForegroundProcess ?? "";
        snapshot.AppSetCount = _appSets.Count;

        // 动作目录的即时状态（M3a）：挂机/`report` 也要能看出"插件装没装、有几个动作"，
        // 否则判读一份 soak 报告时只能看到"触发 N 次"，看不出这些触发到底有没有动作可执行。
        ActionCatalog catalog = _catalog ?? ActionCatalog.Empty(_options.PluginsDirectory ?? PluginHost.DefaultDirectory);
        snapshot.ActionCount = catalog.Actions.Count;
        snapshot.PluginCount = catalog.Plugins.Count(plugin => plugin.Loaded);
        snapshot.PluginFailureCount = catalog.FailedPluginCount;
        snapshot.PluginsDirectory = catalog.PluginsDirectory;

        // 日志清理的即时状态（0.2.1）：界面那行「日志占用 / 上次清理」就靠这几个字段。
        LogUsage usage = _log?.Usage ?? new LogUsage(0, 0, null, 0, 0, 0);
        snapshot.LogFiles = usage.Files;
        snapshot.LogBytes = usage.Bytes;
        snapshot.LogLastCleanupAt = usage.LastCleanupAt?.ToString("o");
        snapshot.LogLastCleanupDeleted = usage.LastDeleted;
        snapshot.LogLastCleanupFreedBytes = usage.LastFreed;
        return snapshot;
    }

    /// <summary>把一条错误记进最近错误环（IPC 的 GetState 会带给界面，最多 10 条）。</summary>
    private void NoteError(string message)
    {
        lock (_recentErrors)
        {
            _recentErrors.Enqueue(message);
            while (_recentErrors.Count > MaxRecentErrors) _recentErrors.Dequeue();
        }
    }

    /// <summary>
    /// 系统关机/注销：**必须就在这个线程上把会话落账**，不能只转给 UI 线程慢慢收尾。
    ///
    /// 实测（2026-09-15 15:00）：WM_QUERYENDSESSION 与 WM_ENDSESSION 只隔 **10 毫秒**，
    /// 托盘模式的收尾要经过「输入线程 → 线程池 → Control.BeginInvoke → UI 线程」两次跳转，
    /// 根本来不及执行 —— 结果是那一场 1.5 小时的挂机会话没写进 soak-history.jsonl（日志里没有 ENGINE_STOP），
    /// 累计时长白白丢掉一段。Stop() 本身是幂等的，所以这里直接落账，
    /// UI 线程随后那次 Stop 自动变成空操作，托盘照常消失。
    /// </summary>
    private void OnSystemShutdownRequested(string reason)
    {
        try
        {
            Stop(reason);
        }
        catch (Exception ex)
        {
            _log?.Error("收到关机请求后落账失败", ex);
        }

        try
        {
            SystemShutdownRequested?.Invoke(reason);
        }
        catch (Exception ex)
        {
            _log?.Error("通知界面退出失败", ex);
        }
    }

    /// <summary>
    /// 定时器回调的统一兜底（0.2.0 S5）。
    /// 线程池定时器（<see cref="System.Threading.Timer"/>）回调里未捕获的异常会**直接终止进程** ——
    /// 0.1.5 的三个周期回调都是裸调用，于是"引擎偶发消失且日志里什么都没有"成了一个无法解释的现象。
    /// </summary>
    private void SafeTick(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            NoteError($"{what} 回调异常：{ex.Message}");
            _log?.Error(what + " 回调异常", ex);
        }
    }

    public void WriteStatusFile()
    {
        if (string.IsNullOrEmpty(_statusPath)) return;

        // 状态写入是引擎里唯一的周期线程：热键录制的超时检查顺路在这里做
        // （没有它，界面崩掉后键盘会被一段永不结束的录制一直吃掉）。
        // S5：它原来在下面的 lock/try **之前**裸调用，一次异常就能带走整个进程 —— 现在自己兜住。
        try
        {
            TickHotkeyRecording();
        }
        catch (Exception ex)
        {
            NoteError("录制超时检查失败：" + ex.Message);
            _log?.Error("录制超时检查失败", ex);
        }

        // 加锁：状态写入有四个来源（启动、状态定时器、配置重载、停止收尾），关机落账还会从
        // 另一个线程进来；两处同时写同一个 temp 文件再改名的后果是其中一次直接抛异常。
        lock (_statusLock)
        {
            try
            {
                DrainTriggerLog();
                DrainDiagnosticLog();
                var snapshot = Snapshot();
                snapshot.Save(_statusPath);

                // 顺手把进度刷进会话标记：被强杀（断电、任务管理器）时，它是唯一能说明"跑到哪儿了"的线索。
                // A1：停止流程一旦开始就**不再刷新** —— 否则 ClearRunning 之后又被写回来。
                // R1：刷新节流到每 6 拍（默认 5 秒 → 约 30 秒一次）。标记只用于"被强杀时补记"，
                // 强杀最多丢 30 秒进度，而写入次数从每天 17280 次降到 2880 次。
                if (!_stopping && ++_statusWritesSinceMarker >= MarkerRefreshEveryStatusWrites)
                {
                    _statusWritesSinceMarker = 0;
                    SessionHistoryStore.UpdateRunning(
                        _options.ConfigDirectory, _options.Profile, Environment.ProcessId, _startedAt, snapshot,
                        _processStartTicks);
                }

                StatusWritten?.Invoke(snapshot);
            }
            catch (Exception ex)
            {
                _log?.Error("写入状态文件失败", ex);
            }
        }
    }

    /// <summary>
    /// 写一行心跳日志。长跑（24–72 小时）后回看日志时，需要能区分"这段时间没人按键"与
    /// "这段时间进程已经死了" —— 没有心跳行时两者在日志里长得一模一样。
    /// </summary>
    private void WriteHeartbeat()
    {
        if (_log is null) return;

        var snapshot = Snapshot();
        _log.Event("HEARTBEAT",
            $"已运行 {snapshot.UptimeSeconds:F0}s；按键事件 {snapshot.KeyEvents}；触发 {snapshot.TriggersFired}；" +
            $"钩子{(snapshot.HookInstalled ? "在装" : "未安装")}；安装/重装 {snapshot.HookInstalls}/{snapshot.HookReinstalls}；" +
            $"距上次钩子事件 {snapshot.MillisecondsSinceLastHookEvent} ms；距上次 RawInput {snapshot.MillisecondsSinceLastRawInput} ms；" +
            $"最长回调 {snapshot.MaxCallbackMicros:F0} 微秒");
    }

    /// <summary>生成运行摘要（供 <c>--report</c> 与人工判读）。</summary>
    public string BuildReport() => BuildReportFor(_options);

    /// <summary>不启动引擎，直接读取状态文件生成摘要。</summary>
    public static string BuildReportFor(EngineOptions options)
    {
        string statusPath = Path.Combine(options.ConfigDirectory, options.StatusFileName);
        var snapshot = StatusSnapshot.TryLoad(statusPath);
        if (snapshot is null)
        {
            return $"未找到状态文件：{statusPath}{Environment.NewLine}" +
                   "（引擎尚未在本实例名下运行过，或状态文件已被清理。）";
        }

        var builder = new StringBuilder(snapshot.ToReport());
        builder.AppendLine();
        builder.AppendLine(SessionHistoryStore.Summarize(
            options.ConfigDirectory, options.Profile,
            SessionHistoryStore.Read(options.ConfigDirectory, options.Profile)));
        builder.AppendLine($"状态文件        : {statusPath}");
        builder.AppendLine($"日志目录        : {Path.Combine(options.ConfigDirectory, "logs")}");
        return builder.ToString();
    }

    public void Stop(string endedBy = "正常停止")
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;

        // A1（0.2.0）：先把这一场落账，再做技术清理。
        // 0.1.5 把记账排在最末尾（释放输入宿主、停 IPC 之后），任一步抛异常或进程被终止，
        // 这一场就整场丢掉；再加上"标记被写回"，同一场还会被记第二遍
        // （实测 150 场里 6 场重复、累计虚高 82.1 小时）。
        _stopping = true;
        bool hookWasInstalledForRecord = _input?.IsHookInstalled ?? false;
        TryAppendSessionRecord(endedBy, hookWasInstalledForRecord);

        // 先停 IPC：拒绝新连接、广播 EngineStopping。顺序按 docs/M2-IPC.md 第七节 ——
        // 客户端要靠 EngineStopping 区分"引擎主动停"与"管道坏了"，所以它必须在管道消失之前发出去。
        // 先停动作执行器（不再接受新动作），再卸载插件程序集（collectible 上下文）。
        // 停执行器**之前**先把还按住的宏收尾：收尾要靠执行器执行插件代码，
        // 而且它必须发生在卸载插件之前 —— 否则那个键就永远留在按下状态了。
        try { ReleaseHeldTriggers("引擎停止"); } catch { }
        try { _executor?.Dispose(); } catch { }        _executor = null;
        try { _toast?.Dispose(); } catch { }           // 提示窗线程是后台线程，收尾时主动关掉
        _toast = null;
        try { _pluginHost?.Dispose(); } catch { }
        _pluginHost = null;

        // 录制中停止：先结束录制再拆钩子，免得留下"键盘还在被吞"的错觉
        // （钩子卸载后吞键自然失效，但日志里应当有一条明确的结束记录）。
        HotkeyRecordingSession? recording = Volatile.Read(ref _recording);
        if (recording is { IsActive: true })
        {
            recording.Stop();
            Volatile.Write(ref _recording, null);
            _log?.Event("HOTKEY_RECORDING", "引擎停止，录制随之结束");
        }

        _leaderHold.Cancel();

        try { _ipc?.Stop(endedBy, TimeSpan.FromSeconds(1)); }
        catch (Exception ex) { _log?.Error("停止 IPC 服务端失败", ex); }

        // M1（0.2.0）：定时器统一回收 —— 0.1.5 是手写清单，_foregroundTimer 因此漏了整整一个版本。
        foreach (System.Threading.Timer? timer in new[]
                 {
                     _statusTimer, _hookDropTimer, _shutdownSimulationTimer, _heartbeatTimer, _foregroundTimer,
                 })
        {
            timer?.Dispose();
        }

        WriteStatusFile();
        // 钩子状态必须在释放输入宿主之前取：否则记录里一律写成"钩子未安装"，与事实不符。
        // （已在进入停止流程时取过一次，这里不再重复记账。）

        _input?.Dispose();
        _log?.Event("ENGINE_STOP", "引擎已停止（" + endedBy + "）");

        var final = Snapshot();
        _log?.Event("ENGINE_SUMMARY",
            $"运行 {final.UptimeSeconds:F0} 秒；按键事件 {final.KeyEvents}；触发 {final.TriggersFired}；" +
            $"钩子安装/重装 {final.HookInstalls}/{final.HookReinstalls}；最长回调 {final.MaxCallbackMicros:F0} 微秒");

        // 会话记录已在进入停止流程的那一刻写过（见 TryAppendSessionRecord）。
        // 这里只删标记，而且必须放在**最后**：此刻定时器都已 Dispose、输入宿主已释放、
        // 状态写入也不再刷新标记，删掉的标记不会再被写回来。

        SessionHistoryStore.ClearRunning(_options.ConfigDirectory, _options.Profile);

        _log?.Dispose();
        _log = null;
    }

    /// <summary>
    /// 把这一场写进会话历史（0.2.0 A1：必须发生在任何技术清理之前，并单独兜住异常）。
    /// 失败只写一条警告：退出不能因为记账失败而卡住。
    /// </summary>
    private void TryAppendSessionRecord(string endedBy, bool hookWasInstalled)
    {
        try
        {
            StatusSnapshot final = Snapshot();

            var record = new SessionRecord(
                final.Profile,
                _startedAt,
                DateTimeOffset.Now,
                final.UptimeSeconds,
                final.KeyEvents,
                final.TriggersFired,
                final.HookInstalls,
                final.HookReinstalls,
                final.SlowCallbacks,
                final.MaxCallbackMicros,
                final.StateResets,
                final.KeyUpsWithoutDown,
                final.MatchRejections,
                final.ConfigSource,
                hookWasInstalled ? endedBy : endedBy + "（结束时钩子未安装）",
                final.HookPlannedReinstalls,
                final.StateResetsByInvalidation,
                final.StateResetsByAppSetSwitch);

            if (!SessionHistoryStore.TryAppend(_options.ConfigDirectory, record))
            {
                _log?.Warn("写入累计挂机记录失败（不影响退出）");
            }
        }
        catch (Exception ex)
        {
            _log?.Error("写入累计挂机记录抛出异常（不影响退出）", ex);
        }
    }

    /// <summary>
    /// 只记账的快速停止（0.2.0 S8）。用于 <c>ProcessExit</c> / <c>UnhandledException</c> /
    /// 控制台关闭事件这类**预算只有秒级**的场合：Windows 不会等我们把 IPC 停完（1 秒）、
    /// 输入线程 join 完（3 秒）。所以这里只做"不丢账"这一件事：
    /// 落一行会话记录、删掉标记、取消延迟窗口，然后立刻返回。
    /// </summary>
    public void TryEmergencyStop(string endedBy)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;

        _stopping = true;

        try
        {
            bool hookWasInstalled = _input?.IsHookInstalled ?? false;
            TryAppendSessionRecord(endedBy, hookWasInstalled);
        }
        catch
        {
            // 连记账都失败就没什么可做的了
        }

        try { _leaderHold.Cancel(); } catch { }
        try { SessionHistoryStore.ClearRunning(_options.ConfigDirectory, _options.Profile); } catch { }
    }

    public void Dispose() => Stop();
}
