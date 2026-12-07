using System.Diagnostics;
using System.Text.Json;
using System.Windows.Forms;
using Kmt.Contracts;
using Kmt.Contracts.Actions;
using Kmt.Core.Config;

namespace Kmt.App;

/// <summary>
/// 界面与引擎之间的那一层：连接、重连、拉起引擎、请求-应答、事件转 UI 线程。
///
/// 为什么单独一层：MainForm 不该知道管道、握手、超时、进程启动这些事 —— 它只该说
/// "把这份文档存下去" 与 "现在引擎是什么状态"。引擎不在时由界面负责把它拉起来（M2b 边界）。
/// </summary>
internal sealed class EngineConnection : IDisposable
{
    private readonly string _profile;
    private readonly string _engineExePath;
    private readonly string? _configDirectory;
    private readonly Control _marshaler;

    private IpcClient? _client;
    private DateTime _lastLaunchUtc = DateTime.MinValue;
    private int _connectFailures;
    private DateTime _nextConnectAttemptUtc = DateTime.MinValue;
    private bool _disposed;

    public EngineConnection(string profile, string engineExePath, Control marshaler, string? configDirectory = null)
    {
        _profile = profile;
        _engineExePath = engineExePath;
        _configDirectory = configDirectory;
        _marshaler = marshaler;

        // 这里刻意**不**自带重连定时器：重连由界面的定时器统一驱动（带退避）。
        // 早先这里有一个 3 秒定时器，它会 dispose 掉正在连接中的客户端并新建一个，
        // 结果是"客户端被换掉了，失败原因却从新客户端上读"——日志里出现空原因，
        // 排查时完全看不懂发生了什么。
    }

    public string Profile => _profile;

    public string EngineExePath => _engineExePath;

    public IpcConnectionState State => _client?.State ?? IpcConnectionState.Disconnected;

    public HelloAckMessage? Handshake => _client?.Handshake;

    public string? LastError { get; private set; }

    public long Revision { get; private set; }

    public StateMessage? LastState { get; private set; }

    /// <summary>引擎被本进程拉起过多少次（状态里显示，便于排查"怎么有两个引擎"）。</summary>
    public int LaunchedCount { get; private set; }

    public event Action? StateChanged;

    /// <summary>引擎事件（已切到 UI 线程）。</summary>
    public event Action<EventMessage>? EventReceived;

    /// <summary>
    /// 首次连接（或重连）。<paramref name="launchIfMissing"/> 为 true 且管道不存在时，
    /// 由界面把 <c>Kmt.Engine.exe</c> 拉起来（M2b 边界：引擎常驻、界面按需启动）。
    ///
    /// **会阻塞最长 <c>ConnectTimeoutMs + 应答超时</c>**，所以调用方必须放在后台线程上
    /// （界面线程上直连会让窗口"假死"，实测过）。
    /// </summary>
    public bool EnsureConnected(bool launchIfMissing)
    {
        if (_disposed) return false;

        // 用局部变量持有客户端：字段可能被别处替换，读字段会读到"另一个客户端"的错误信息。
        IpcClient client = _client ??= new IpcClient(IpcProtocol.PipeNameFor(_profile), "Kmt.App/0.1.0");
        client.EventReceived -= OnEventFromEngine;
        client.EventReceived += OnEventFromEngine;

        if (client.State != IpcConnectionState.Disconnected) return true;

        // 退避：连接失败后不要每秒重试。每次尝试要等管道连接超时（3 秒），
        // 无节流地重试会把界面变成"一直在连接"（而且日志会被刷满）。
        if (DateTime.UtcNow < _nextConnectAttemptUtc) return false;

        long started = Environment.TickCount64;

        if (client.Connect())
        {
            LastError = client.LastError;
            client.Subscribe();
            LoadState();
            _connectFailures = 0;
            _nextConnectAttemptUtc = DateTime.MinValue;
            AppLog.Info($"已连接引擎（{Environment.TickCount64 - started} ms，协议 v{client.Handshake?.ProtocolVersion}，" +
                        $"修订号 {Revision}，只读={client.ReadOnly}）");
            RaiseStateChanged();
            return true;
        }

        LastError = client.LastError ?? "连接引擎失败（未给出原因）";
        _connectFailures++;
        int backoffSeconds = Math.Min(15, 2 << Math.Min(_connectFailures - 1, 3));   // 2,4,8,15,15…
        _nextConnectAttemptUtc = DateTime.UtcNow.AddSeconds(backoffSeconds);
        AppLog.Warn($"连接引擎失败（{Environment.TickCount64 - started} ms，第 {_connectFailures} 次，" +
                    $"{backoffSeconds} 秒后重试）：{LastError}");

        if (launchIfMissing && LooksLikeEngineMissing(LastError)) LaunchEngine();

        RaiseStateChanged();
        return false;
    }

    /// <summary>拉取全量状态（界面渲染的输入）。</summary>
    public StateMessage? LoadState()
    {
        if (_client is null || _client.State == IpcConnectionState.Disconnected) return null;

        var state = _client.Request<StateMessage>(new GetStateMessage());
        if (state is null)
        {
            LastError = _client.LastError;
            AppLog.Warn("读取引擎状态失败：" + LastError);
            RaiseStateChanged();
            return null;
        }

        LastState = state;
        Revision = state.Revision;
        LastError = null;
        RaiseStateChanged();
        return state;
    }

    /// <summary>整档替换。失败时返回 null，原因见 <see cref="LastError"/> 与 <see cref="LastErrorCode"/>。</summary>
    public ChangeAppliedMessage? ApplyChanges(JsonElement document, long baseRevision, string note)
    {
        if (_client is null || _client.State == IpcConnectionState.Disconnected)
        {
            LastError = "未连接引擎";
            AppLog.Warn("保存被跳过：未连接引擎");
            return null;
        }

        long started = Environment.TickCount64;
        var applied = _client.Request<ChangeAppliedMessage>(new ApplyChangesMessage(baseRevision, document, note));

        if (applied is null)
        {
            // 协议层失败（含被降级为只读）与业务性拒绝要分开告诉用户。
            LastError = _client.LastError;
            LastErrorCode = _client.LastErrorCode;
            AppLog.Error($"保存失败（连接层，{Environment.TickCount64 - started} ms）：{LastError}");
            return null;
        }

        if (applied.Applied)
        {
            Revision = applied.Revision;
            AppLog.Info($"保存成功（{Environment.TickCount64 - started} ms）：修订号 {applied.Revision}，" +
                        $"改动 {applied.Changes.Count} 项，警告 {applied.Warnings.Count} 条");
        }
        else
        {
            LastErrorCode = ErrorCodeOf(applied.Error);
            AppLog.Warn($"保存被拒绝（{Environment.TickCount64 - started} ms）：{applied.Error}");
        }

        return applied;
    }

    /// <summary>
    /// 请求引擎开始录制热键（引擎在**自己的键盘钩子**上录，录制期间吞掉全部按键）。
    /// 结果经 <c>hotkey_recorded</c> 事件回来；这里只回"有没有开始"。
    /// 失败返回 null，原因见 <see cref="LastError"/>。
    /// </summary>
    public HotkeyRecordingMessage? BeginHotkeyRecording(int? totalTimeoutMs = null, int? idleTimeoutMs = null)
    {
        if (_client is null || _client.State == IpcConnectionState.Disconnected)
        {
            LastError = "未连接引擎";
            AppLog.Warn("开始录制热键被跳过：未连接引擎");
            return null;
        }

        var response = _client.Request<HotkeyRecordingMessage>(
            new BeginHotkeyRecordingMessage { TotalTimeoutMs = totalTimeoutMs, IdleTimeoutMs = idleTimeoutMs });

        LastError = _client.LastError;
        LastErrorCode = _client.LastErrorCode;

        if (response is null) AppLog.Warn("开始录制热键失败：" + LastError);
        else AppLog.Info($"录制热键：active={response.Active} ok={response.Ok} {response.Message}");

        return response;
    }

    /// <summary>请求引擎取消录制（界面关掉编辑区/断开连接）。</summary>
    public HotkeyRecordingMessage? CancelHotkeyRecording()
    {
        if (_client is null || _client.State == IpcConnectionState.Disconnected) return null;

        var response = _client.Request<HotkeyRecordingMessage>(new CancelHotkeyRecordingMessage());
        LastError = _client.LastError;
        LastErrorCode = _client.LastErrorCode;
        if (response is not null) AppLog.Info("已请求取消录制热键");
        return response;
    }

    /// <summary>
    /// 取动作目录（界面渲染动作界面的唯一输入）。引擎是插件的唯一宿主，界面不加载插件程序集。
    /// 失败返回 null，原因见 <see cref="LastError"/>。
    /// </summary>
    public ActionCatalogSnapshot? GetActions()
    {
        if (_client is null || _client.State == IpcConnectionState.Disconnected) return null;

        ActionsMessage? answer = _client.Request<ActionsMessage>(new GetActionsMessage());
        if (answer is null)
        {
            LastError = _client.LastError;
            LastErrorCode = _client.LastErrorCode;
            AppLog.Warn("读取动作目录失败：" + LastError);
            return null;
        }

        return new ActionCatalogSnapshot(answer.ActionContractVersion, answer.PluginsDirectory,
            answer.Actions, answer.Plugins);
    }

    /// <summary>试运行一个动作一次：不写配置、不改宏状态。结果由调用方显示。</summary>
    public TryRunResultMessage? TryRunAction(string actionId, ActionParameters parameters, string? macroId)
    {
        if (_client is null || _client.State == IpcConnectionState.Disconnected)
        {
            LastError = "未连接引擎";
            return null;
        }

        TryRunResultMessage? result = _client.Request<TryRunResultMessage>(
            new TryRunActionMessage(actionId, parameters, macroId));

        LastError = _client.LastError;
        LastErrorCode = _client.LastErrorCode;
        return result;
    }

    public SwitchResultMessage? SelectPreset(string presetId)    {
        if (_client is null) return null;

        var result = _client.Request<SwitchResultMessage>(new SelectPresetMessage(presetId));
        LastError = _client.LastError;
        LastErrorCode = _client.LastErrorCode;

        AppLog.Info(result is { Applied: true }
            ? $"切换生效配置成功：{result.ActivePresetId}（{result.ActivePresetName}）"
            : $"切换生效配置失败：{result?.Error ?? LastError}");

        if (result is { Applied: true }) LoadState();
        return result;
    }

    public SwitchResultMessage? SelectAppSet(string? appSetId)
    {
        if (_client is null) return null;

        var result = _client.Request<SwitchResultMessage>(new SelectAppSetMessage(appSetId));
        LastError = _client.LastError;
        LastErrorCode = _client.LastErrorCode;

        AppLog.Info(result is { Applied: true }
            ? $"应用套切换成功：{(appSetId is null ? "恢复自动" : appSetId)}（锁定={result.AppSetLocked}）"
            : $"应用套切换失败：{result?.Error ?? LastError}");

        if (result is { Applied: true }) LoadState();
        return result;
    }

    public ReloadResultMessage? ReloadFromDisk()
    {
        if (_client is null) return null;

        var result = _client.Request<ReloadResultMessage>(new ReloadFromDiskMessage());
        LastError = _client.LastError;
        if (result is not null) LoadState();
        return result;
    }

    /// <summary>
    /// 设置全局「启用宏」开关（M3b）：只改引擎的运行期状态、**不写配置**，重启引擎后恢复启用。
    /// 返回设置之后的真实状态（失败时为 null，调用方据此把勾选框掰回引擎的那一份）。
    /// </summary>
    public bool? SetMacrosActive(bool active, string reason)
    {
        if (_client is null) return null;

        var result = _client.Request<MacrosActiveResultMessage>(new SetMacrosActiveMessage(active, reason));
        LastError = _client.LastError;
        LastErrorCode = _client.LastErrorCode;

        if (result is { Applied: true })
        {
            AppLog.Info($"全局宏开关：{(result.MacrosActive ? "已启用" : "已暂停")}（{reason}）");
            LoadState();
            return result.MacrosActive;
        }

        AppLog.Info($"全局宏开关设置失败：{result?.Error ?? LastError}");
        return null;
    }

    public string? LastErrorCode { get; private set; }

    /// <summary>把引擎返回的 <c>error</c> 文本（形如 <c>EStaleRevision：…</c>）里的错误码取出来。</summary>
    private static string? ErrorCodeOf(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return null;

        int index = error.IndexOf('：');
        return index > 0 ? error[..index] : error;
    }

    /// <summary>
    /// 丢弃当前客户端（下次 <see cref="EnsureConnected"/> 会新建一个）。
    /// **只能在确定没有正在进行的连接尝试时调用**，否则会把别人正在用的客户端换掉。
    /// </summary>
    public void ResetClient()
    {
        if (_disposed) return;
        if (_client is null) return;
        if (_client.State != IpcConnectionState.Disconnected) return;

        _client.EventReceived -= OnEventFromEngine;
        _client.Dispose();
        _client = null;
        AppLog.Info("已重置连接客户端（下次刷新时重连）");
    }

    private static bool LooksLikeEngineMissing(string? error) =>
        error is not null &&
        (error.Contains("超时", StringComparison.Ordinal) || error.Contains("连接引擎失败", StringComparison.Ordinal));

    private void LaunchEngine()
    {
        // 30 秒内只尝试一次：否则每 3 秒的重连都会再拉一个进程，最后变成一堆引擎抢同一个实例名。
        if (DateTime.UtcNow - _lastLaunchUtc < TimeSpan.FromSeconds(30)) return;
        _lastLaunchUtc = DateTime.UtcNow;

        if (!File.Exists(_engineExePath))
        {
            LastError = "找不到引擎程序：" + _engineExePath;
            return;
        }

        try
        {
            // --allow-swallow：M3 起动作会**用**到吞键（leader 抢占、改键的"按住穿透"都要求
            // 触发键被拦下），而引擎默认不允许吞键（那是 M1"还没有动作"时代的默认值）。
            // 界面既然承担了"按需把引擎拉起来"，就得给出能用的默认值 —— 否则用户双击界面之后
            // 遇到的是"热键有反应、但原按键照样漏给系统"这种查不出原因的行为。
            // 想自己精细控制就自己起引擎（那时界面只连不管）。
            string arguments = $"--profile {_profile} --allow-swallow" +
                               (_configDirectory is { Length: > 0 } directory ? $" --config-dir \"{directory}\"" : "");

            Process.Start(new ProcessStartInfo
            {
                FileName = _engineExePath,
                Arguments = arguments,
                UseShellExecute = true,
            });

            AppLog.Info($"按需拉起引擎：{_engineExePath} {arguments}");
            LaunchedCount++;
        }
        catch (Exception ex)
        {
            LastError = "启动引擎失败：" + ex.Message;
        }
    }

    private void OnEventFromEngine(EventMessage evt)
    {
        // 客户端回调在读循环线程上：必须切回 UI 线程再交给界面。
        try
        {
            if (_marshaler.IsHandleCreated)
            {
                _marshaler.BeginInvoke(new Action(() => EventReceived?.Invoke(evt)));
            }
        }
        catch
        {
            // 界面正在关闭：丢掉事件即可
        }
    }

    private void RaiseStateChanged()
    {
        try
        {
            if (_marshaler.IsHandleCreated) _marshaler.BeginInvoke(new Action(() => StateChanged?.Invoke()));
            else StateChanged?.Invoke();
        }
        catch
        {
            // 界面已关闭
        }
    }

    public void Dispose()
    {
        _disposed = true;

        if (_client is not null)
        {
            _client.EventReceived -= OnEventFromEngine;
            _client.Dispose();
            _client = null;
        }
    }
}
