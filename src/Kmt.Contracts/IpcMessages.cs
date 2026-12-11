using System.Text.Json;
using System.Text.Json.Serialization;
using Kmt.Contracts.Actions;

namespace Kmt.Contracts;

/// <summary>
/// 所有消息的基类。序列化时每个派生类型都会写出自己的 <c>type</c> 常量（见各记录的 override）。
/// </summary>
public abstract record IpcMessage
{
    [JsonPropertyName("type")]
    public abstract string Type { get; }
}

public sealed record HelloMessage(
    [property: JsonPropertyName("protocolVersion"), JsonRequired] int ProtocolVersion,
    [property: JsonPropertyName("client")] string? Client = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.Hello;
}

public sealed record HelloAckMessage(
    [property: JsonPropertyName("protocolVersion"), JsonRequired] int ProtocolVersion,
    [property: JsonPropertyName("engineVersion"), JsonRequired] string EngineVersion,
    [property: JsonPropertyName("profile"), JsonRequired] string Profile,
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("readOnly")] bool ReadOnly,
    [property: JsonPropertyName("noHook")] bool NoHook,
    [property: JsonPropertyName("warning")] string? Warning = null,
    // 界面要能"打开日志目录"、也要知道自己的配置落在哪：让引擎直接告诉它，而不是让界面去猜默认路径。
    [property: JsonPropertyName("configDirectory")] string? ConfigDirectory = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.HelloAck;
}

public sealed record PingMessage(
    [property: JsonPropertyName("nonce")] string? Nonce = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.Ping;
}

public sealed record PongMessage(
    [property: JsonPropertyName("nonce")] string? Nonce,
    [property: JsonPropertyName("uptimeMs"), JsonRequired] long UptimeMs) : IpcMessage
{
    public override string Type => IpcMessageTypes.Pong;
}

public sealed record GetStateMessage : IpcMessage
{
    public override string Type => IpcMessageTypes.GetState;
}

/// <summary>
/// 计数快照。字段与 <c>status.*.json</c> 同源 —— 两套口径会立刻产生"界面显示的数和报告对不上"的争议。
/// </summary>
public sealed record IpcCounters(
    [property: JsonPropertyName("hookInstalls")] long HookInstalls,
    [property: JsonPropertyName("hookReinstalls")] long HookReinstalls,
    [property: JsonPropertyName("keyEvents")] long KeyEvents,
    [property: JsonPropertyName("triggersFired")] long TriggersFired,
    [property: JsonPropertyName("rawInputEvents")] long RawInputEvents,
    [property: JsonPropertyName("rawEventsWithoutVKey")] long RawEventsWithoutVKey,
    [property: JsonPropertyName("slowCallbacks")] long SlowCallbacks,
    [property: JsonPropertyName("maxCallbackMicros")] double MaxCallbackMicros,
    [property: JsonPropertyName("stateResets")] long StateResets,
    [property: JsonPropertyName("livenessRacesIgnored")] long LivenessRacesIgnored,
    [property: JsonPropertyName("configReloads")] long ConfigReloads,
    // 0.2.0（S6）：stateResets 的拆分。旧字段继续有效（= 两者之和），这三个一起发，
    // 客户端不看新字段也不会错，只是无法区分"切套"与"钩子重装"。
    [property: JsonPropertyName("stateResetsByInvalidation")] long StateResetsByInvalidation = 0,
    [property: JsonPropertyName("stateResetsByAppSetSwitch")] long StateResetsByAppSetSwitch = 0);

/// <summary>
/// 全量状态。<c>Macros</c> 直接给完整的 v3 配置文档（引擎是唯一真源），界面拿这一份就能渲染两层结构。
/// 运行期字段（当前顶层、当前应用套、是否手动锁定、前台进程）与 <c>status.*.json</c> 同源。
/// </summary>
public sealed record StateMessage(
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("configSource")] string? ConfigSource,
    [property: JsonPropertyName("configHealthy")] bool ConfigHealthy,
    [property: JsonPropertyName("macros"), JsonRequired] JsonElement Macros,
    [property: JsonPropertyName("counters"), JsonRequired] IpcCounters Counters,
    [property: JsonPropertyName("lastErrors")] IReadOnlyList<string> LastErrors,
    [property: JsonPropertyName("hookInstalled")] bool HookInstalled,
    [property: JsonPropertyName("noHook")] bool NoHook,
    [property: JsonPropertyName("statusWrittenAt")] string? StatusWrittenAt,
    [property: JsonPropertyName("activePresetId")] string? ActivePresetId = null,
    [property: JsonPropertyName("activePresetName")] string? ActivePresetName = null,
    [property: JsonPropertyName("activeAppSetId")] string? ActiveAppSetId = null,
    [property: JsonPropertyName("activeAppSetName")] string? ActiveAppSetName = null,
    [property: JsonPropertyName("appSetLocked")] bool AppSetLocked = false,
    [property: JsonPropertyName("appSetCount")] int AppSetCount = 0,
    [property: JsonPropertyName("foregroundProcess")] string? ForegroundProcess = null,
    [property: JsonPropertyName("configError")] string? ConfigError = null,
    [property: JsonPropertyName("actionCount")] int ActionCount = 0,
    [property: JsonPropertyName("pluginCount")] int PluginCount = 0,
    [property: JsonPropertyName("pluginFailureCount")] int PluginFailureCount = 0,
    [property: JsonPropertyName("pluginsDirectory")] string? PluginsDirectory = null,
    [property: JsonPropertyName("macrosActive")] bool MacrosActive = true,
    // 日志清理的只读状态（0.2.1 本地增量）：引擎**只报自己那份** engine-*.log 的占用与上次清理结果；
    // 界面自己那份由界面本地扫描。协议版本不动 —— 这些是新增的可选字段，老客户端不看即可。
    [property: JsonPropertyName("logFiles")] int LogFiles = 0,
    [property: JsonPropertyName("logBytes")] long LogBytes = 0,
    [property: JsonPropertyName("logLastCleanupAt")] string? LogLastCleanupAt = null,
    [property: JsonPropertyName("logLastCleanupDeleted")] int LogLastCleanupDeleted = 0,
    [property: JsonPropertyName("logLastCleanupFreedBytes")] long LogLastCleanupFreedBytes = 0) : IpcMessage
{
    public override string Type => IpcMessageTypes.State;
}

public sealed record ReloadFromDiskMessage : IpcMessage
{
    public override string Type => IpcMessageTypes.ReloadFromDisk;
}

public sealed record ReloadResultMessage(
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("healthy")] bool Healthy,
    [property: JsonPropertyName("macroCount")] int MacroCount,
    [property: JsonPropertyName("compiledMacroCount")] int CompiledMacroCount,
    [property: JsonPropertyName("warnings"), JsonRequired] IReadOnlyList<string> Warnings,
    [property: JsonPropertyName("error")] string? Error = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.ReloadResult;
}

public sealed record SubscribeMessage : IpcMessage
{
    public override string Type => IpcMessageTypes.Subscribe;
}

/// <summary>
/// 整档替换：客户端提交**完整**的 v3 文档（不是增量），引擎校验版本号与 <c>BaseRevision</c> 后
/// 原子落盘、重建触发集，并把差异写进审计日志（CONFIG_APPLIED）与 <c>config_applied</c> 事件。
///
/// 为什么是整档而不是增量补丁：增量补丁需要服务端实现一套同样复杂的合并语义，而两边的合并结果
/// 一旦不一致就会静默丢改动；整档替换把"谁赢"这件事简化成一次 revision 比较。
/// </summary>
public sealed record ApplyChangesMessage(
    [property: JsonPropertyName("baseRevision"), JsonRequired] long BaseRevision,
    [property: JsonPropertyName("document"), JsonRequired] JsonElement Document,
    [property: JsonPropertyName("note")] string? Note = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.ApplyChanges;
}

/// <summary>一处改动的线上表示（scope/kind 的取值见 docs/M2B-ACCEPTANCE.md 与引擎日志的 CONFIG_APPLIED）。</summary>
public sealed record IpcConfigChange(
    [property: JsonPropertyName("scope"), JsonRequired] string Scope,
    [property: JsonPropertyName("kind"), JsonRequired] string Kind,
    [property: JsonPropertyName("path"), JsonRequired] string Path,
    [property: JsonPropertyName("detail")] string? Detail = null);

/// <summary>
/// 写入结果。<c>Applied=false</c> 时磁盘**一定**没有被改动，<c>error</c> 说明原因
/// （EInvalidConfig / EStaleRevision / EReadOnly）。
/// </summary>
public sealed record ChangeAppliedMessage(
    [property: JsonPropertyName("revision"), JsonRequired] long Revision,
    [property: JsonPropertyName("applied"), JsonRequired] bool Applied,
    [property: JsonPropertyName("changes"), JsonRequired] IReadOnlyList<IpcConfigChange> Changes,
    [property: JsonPropertyName("warnings"), JsonRequired] IReadOnlyList<string> Warnings,
    [property: JsonPropertyName("truncated")] bool Truncated = false,
    [property: JsonPropertyName("error")] string? Error = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.ChangeApplied;
}

/// <summary>切换顶层宏配置（界面下拉框与托盘菜单共用这条路）。会持久化到 settings.activePresetId。</summary>
public sealed record SelectPresetMessage(
    [property: JsonPropertyName("presetId"), JsonRequired] string PresetId) : IpcMessage
{
    public override string Type => IpcMessageTypes.SelectPreset;
}

/// <summary>手动选择应用套（锁定）；<c>AppSetId = null</c> 表示"恢复自动"，即解除锁定。</summary>
public sealed record SelectAppSetMessage(
    [property: JsonPropertyName("appSetId")] string? AppSetId = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.SelectAppSet;
}

/// <summary>切换结果：无论成功失败都回当前运行期状态，界面不必再补一次 GetState。</summary>
public sealed record SwitchResultMessage(
    [property: JsonPropertyName("applied"), JsonRequired] bool Applied,
    [property: JsonPropertyName("activePresetId")] string? ActivePresetId = null,
    [property: JsonPropertyName("activePresetName")] string? ActivePresetName = null,
    [property: JsonPropertyName("activeAppSetId")] string? ActiveAppSetId = null,
    [property: JsonPropertyName("activeAppSetName")] string? ActiveAppSetName = null,
    [property: JsonPropertyName("appSetLocked")] bool AppSetLocked = false,
    [property: JsonPropertyName("error")] string? Error = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.SwitchResult;
}

/// <summary>
/// 取动作目录（M3a）。界面**不加载插件程序集**，它渲染动作界面所依据的 schema 全部来自这里 ——
/// 引擎是插件的唯一宿主，也是动作知识的唯一真源。
/// </summary>
public sealed record GetActionsMessage : IpcMessage
{
    public override string Type => IpcMessageTypes.GetActions;
}

/// <summary>
/// 动作目录应答：可用动作 + 每个插件的加载结果（失败原因也如实带出来，界面要能说清"为什么没有动作"）。
/// </summary>
public sealed record ActionsMessage(
    [property: JsonPropertyName("actionContractVersion"), JsonRequired] int ActionContractVersion,
    [property: JsonPropertyName("pluginsDirectory"), JsonRequired] string PluginsDirectory,
    [property: JsonPropertyName("actions"), JsonRequired] IReadOnlyList<ActionDescriptor> Actions,
    [property: JsonPropertyName("plugins"), JsonRequired] IReadOnlyList<PluginDescriptor> Plugins) : IpcMessage
{
    public override string Type => IpcMessageTypes.Actions;
}

/// <summary>
/// 试运行一个动作**一次**：不写配置、不改宏状态，纯粹让用户确认"这么填能不能跑通"。
/// <c>MacroId</c> 可选，仅用于日志里说清是谁在试运行。
/// </summary>
public sealed record TryRunActionMessage(
    [property: JsonPropertyName("actionId"), JsonRequired] string ActionId,
    [property: JsonPropertyName("parameters"), JsonRequired] ActionParameters Parameters,
    [property: JsonPropertyName("macroId")] string? MacroId = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.TryRunAction;
}

/// <summary>试运行结果：成败、一行说明、耗时；超时单独标出来（与"插件抛异常"区分）。</summary>
public sealed record TryRunResultMessage(
    [property: JsonPropertyName("ok"), JsonRequired] bool Ok,
    [property: JsonPropertyName("message"), JsonRequired] string Message,
    [property: JsonPropertyName("elapsedMs"), JsonRequired] long ElapsedMs,
    [property: JsonPropertyName("timedOut")] bool TimedOut = false,
    [property: JsonPropertyName("error")] string? Error = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.TryRunResult;
}

/// <summary>
/// 设置全局「启用宏」开关（M3b，C→S）。
///
/// 这个开关是**运行期状态**：只影响本次引擎会话，**绝不写进配置** —— 关掉宏是"我现在不想让宏生效"，
/// 而不是"我要把配置改成永久停用"。引擎/机器重启后恢复为启用。
/// </summary>
public sealed record SetMacrosActiveMessage(
    [property: JsonPropertyName("active"), JsonRequired] bool Active,
    [property: JsonPropertyName("reason")] string? Reason = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.SetMacrosActive;
}

/// <summary>设置结果：回设置之后的真实状态（无论成败，界面据此对齐勾选框，不必再补一次 GetState）。</summary>
public sealed record MacrosActiveResultMessage(
    [property: JsonPropertyName("applied"), JsonRequired] bool Applied,
    [property: JsonPropertyName("macrosActive"), JsonRequired] bool MacrosActive,
    [property: JsonPropertyName("error")] string? Error = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.MacrosActiveResult;
}

/// <summary>
/// 开始录制热键（M3a 输入片）。
///
/// 为什么录制要由**引擎**做，而不是界面自己收按键：界面（WinForms 窗口）拿不到 Win 组合，
/// 也看不到 Copilot 键（它被 shell 当成 win+shift+F23 拦掉），而且无法屏蔽系统快捷键
/// （录制时按 Win+S 直接弹出搜索、Win+L 直接锁屏）。引擎手上已经有唯一的那个键盘钩子，
/// 录制期间它把按键全部吞掉，只把"录到了什么"回给界面。
/// </summary>
public sealed record BeginHotkeyRecordingMessage : IpcMessage
{
    public override string Type => IpcMessageTypes.BeginHotkeyRecording;

    /// <summary>整段录制的上限（毫秒）；不填用引擎默认值。</summary>
    [JsonPropertyName("totalTimeoutMs")] public int? TotalTimeoutMs { get; init; }

    /// <summary>一个键都没按到的空等上限（毫秒）；不填用引擎默认值。</summary>
    [JsonPropertyName("idleTimeoutMs")] public int? IdleTimeoutMs { get; init; }
}

/// <summary>取消录制（界面关掉了编辑区/失去焦点）。Esc 由引擎自己识别，不必发这条。</summary>
public sealed record CancelHotkeyRecordingMessage : IpcMessage
{
    public override string Type => IpcMessageTypes.CancelHotkeyRecording;
}

/// <summary>
/// 录制状态应答：<see cref="Active"/> 表示"现在正在录"。
/// 开始失败时给出原因（例如引擎以 <c>--no-hook</c> 启动：没有钩子，录不了），
/// <see cref="Message"/> 是给用户看的一行说明。
/// </summary>
public sealed record HotkeyRecordingMessage(
    [property: JsonPropertyName("active"), JsonRequired] bool Active,
    [property: JsonPropertyName("ok"), JsonRequired] bool Ok,
    [property: JsonPropertyName("totalTimeoutMs")] int TotalTimeoutMs = 0,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("message")] string? Message = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.HotkeyRecording;
}

/// <summary><c>NextSeq</c> 是"下一个事件的序号"，客户端据此判断自己有没有漏收。</summary>
public sealed record SubscribedMessage(
    [property: JsonPropertyName("nextSeq")] long NextSeq) : IpcMessage
{
    public override string Type => IpcMessageTypes.Subscribed;
}

public sealed record EventMessage(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("monotonicMs")] long MonotonicMs,
    [property: JsonPropertyName("at")] DateTimeOffset At,
    [property: JsonPropertyName("kind"), JsonRequired] string Kind,
    [property: JsonPropertyName("payload"), JsonRequired] JsonElement Payload) : IpcMessage
{
    public override string Type => IpcMessageTypes.Event;
}

public sealed record ShutdownMessage(
    [property: JsonPropertyName("reason")] string? Reason = null) : IpcMessage
{
    public override string Type => IpcMessageTypes.Shutdown;
}

public sealed record ShutdownAckMessage(
    [property: JsonPropertyName("accepted")] bool Accepted) : IpcMessage
{
    public override string Type => IpcMessageTypes.ShutdownAck;
}

public sealed record EngineStoppingMessage(
    [property: JsonPropertyName("reason"), JsonRequired] string Reason,
    [property: JsonPropertyName("uptimeMs")] long UptimeMs) : IpcMessage
{
    public override string Type => IpcMessageTypes.EngineStopping;
}

public sealed record ErrorMessage(
    [property: JsonPropertyName("code"), JsonRequired] string Code,
    [property: JsonPropertyName("message"), JsonRequired] string Message,
    [property: JsonPropertyName("detail")] string? Detail = null,
    [property: JsonPropertyName("fatal")] bool Fatal = false) : IpcMessage
{
    public override string Type => IpcMessageTypes.Error;
}

/// <summary>解码结果：要么拿到消息，要么拿到一个协议错误（<see cref="IpcErrorCodes"/>）。</summary>
public readonly record struct IpcDecodeResult(IpcMessage? Message, string? ErrorCode, string? ErrorMessage)
{
    public bool Ok => Message is not null;

    public static IpcDecodeResult Success(IpcMessage message) => new(message, null, null);
    public static IpcDecodeResult Failure(string code, string message) => new(null, code, message);
}

/// <summary>
/// 编解码：一行一条 JSON（UTF-8、以 LF 分帧，行内不出现裸换行）。
///
/// 这里的错误分类是协议的一部分，不"随手抛异常"：坏帧（EBadFrame）与字段错（EBadRequest）与
/// 未知消息（EUnknownMessage）对客户端意味着完全不同的修法，服务端会照原样回给客户端。
/// </summary>
public static class IpcCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 序列化为一行 JSON（不含结尾换行；换行由发送方按帧格式补）。
    ///
    /// 必须按**运行时类型**序列化：参数类型是基类 <see cref="IpcMessage"/>，若直接序列化基类，
    /// System.Text.Json 只会写出基类属性（也就是只剩一个 <c>type</c>），所有字段都会静默丢失 ——
    /// 这个坑由 IpcContractTests 的"字段必须写出"用例守着。
    /// </summary>
    public static string Encode(IpcMessage message) =>
        JsonSerializer.Serialize(message, message.GetType(), Options);

    /// <summary>按 type 字段分派解码；失败时给出可回给客户端的错误码与说明。</summary>
    public static IpcDecodeResult Decode(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return IpcDecodeResult.Failure(IpcErrorCodes.BadFrame, "空行");

        if (System.Text.Encoding.UTF8.GetByteCount(line) > IpcProtocol.MaxLineBytes)
            return IpcDecodeResult.Failure(IpcErrorCodes.BadFrame, $"单行超过 {IpcProtocol.MaxLineBytes} 字节上限");

        string? type;
        try
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return IpcDecodeResult.Failure(IpcErrorCodes.BadFrame, "顶层不是 JSON 对象");

            if (!document.RootElement.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
                return IpcDecodeResult.Failure(IpcErrorCodes.BadFrame, "缺少字符串字段 type");

            type = typeElement.GetString();
        }
        catch (JsonException ex)
        {
            return IpcDecodeResult.Failure(IpcErrorCodes.BadFrame, "非法 JSON：" + ex.Message);
        }

        try
        {
            IpcMessage? message = type switch
            {
                // 客户端 → 引擎
                IpcMessageTypes.Hello => JsonSerializer.Deserialize<HelloMessage>(line, Options),
                IpcMessageTypes.Ping => JsonSerializer.Deserialize<PingMessage>(line, Options),
                IpcMessageTypes.GetState => JsonSerializer.Deserialize<GetStateMessage>(line, Options),
                IpcMessageTypes.ReloadFromDisk => JsonSerializer.Deserialize<ReloadFromDiskMessage>(line, Options),
                IpcMessageTypes.ApplyChanges => JsonSerializer.Deserialize<ApplyChangesMessage>(line, Options),
                IpcMessageTypes.SelectPreset => JsonSerializer.Deserialize<SelectPresetMessage>(line, Options),
                IpcMessageTypes.SelectAppSet => JsonSerializer.Deserialize<SelectAppSetMessage>(line, Options),
                IpcMessageTypes.GetActions => JsonSerializer.Deserialize<GetActionsMessage>(line, Options),
                IpcMessageTypes.TryRunAction => JsonSerializer.Deserialize<TryRunActionMessage>(line, Options),
                IpcMessageTypes.SetMacrosActive => JsonSerializer.Deserialize<SetMacrosActiveMessage>(line, Options),
                IpcMessageTypes.BeginHotkeyRecording => JsonSerializer.Deserialize<BeginHotkeyRecordingMessage>(line, Options),
                IpcMessageTypes.CancelHotkeyRecording => JsonSerializer.Deserialize<CancelHotkeyRecordingMessage>(line, Options),
                IpcMessageTypes.Subscribe => JsonSerializer.Deserialize<SubscribeMessage>(line, Options),
                IpcMessageTypes.Shutdown => JsonSerializer.Deserialize<ShutdownMessage>(line, Options),

                // 引擎 → 客户端（客户端侧同样需要解码，所以编解码表必须覆盖两个方向）
                IpcMessageTypes.HelloAck => JsonSerializer.Deserialize<HelloAckMessage>(line, Options),
                IpcMessageTypes.Pong => JsonSerializer.Deserialize<PongMessage>(line, Options),
                IpcMessageTypes.State => JsonSerializer.Deserialize<StateMessage>(line, Options),
                IpcMessageTypes.ReloadResult => JsonSerializer.Deserialize<ReloadResultMessage>(line, Options),
                IpcMessageTypes.ChangeApplied => JsonSerializer.Deserialize<ChangeAppliedMessage>(line, Options),
                IpcMessageTypes.SwitchResult => JsonSerializer.Deserialize<SwitchResultMessage>(line, Options),
                IpcMessageTypes.Actions => JsonSerializer.Deserialize<ActionsMessage>(line, Options),
                IpcMessageTypes.TryRunResult => JsonSerializer.Deserialize<TryRunResultMessage>(line, Options),
                IpcMessageTypes.MacrosActiveResult => JsonSerializer.Deserialize<MacrosActiveResultMessage>(line, Options),
                IpcMessageTypes.HotkeyRecording => JsonSerializer.Deserialize<HotkeyRecordingMessage>(line, Options),
                IpcMessageTypes.Subscribed => JsonSerializer.Deserialize<SubscribedMessage>(line, Options),
                IpcMessageTypes.Event => JsonSerializer.Deserialize<EventMessage>(line, Options),
                IpcMessageTypes.ShutdownAck => JsonSerializer.Deserialize<ShutdownAckMessage>(line, Options),
                IpcMessageTypes.EngineStopping => JsonSerializer.Deserialize<EngineStoppingMessage>(line, Options),
                IpcMessageTypes.Error => JsonSerializer.Deserialize<ErrorMessage>(line, Options),

                _ => null,
            };

            return message is null
                ? IpcDecodeResult.Failure(IpcErrorCodes.UnknownMessage, "未识别的消息类型：" + type)
                : IpcDecodeResult.Success(message);
        }
        catch (JsonException ex)
        {
            return IpcDecodeResult.Failure(IpcErrorCodes.BadRequest, $"字段缺失或类型错误：{ex.Message}");
        }
    }
}
