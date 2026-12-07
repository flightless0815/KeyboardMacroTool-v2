namespace Kmt.Contracts;

/// <summary>
/// 协议常量与纯策略：版本、寻址、限额、握手判定、只读模式下的白名单、错误码。
/// 全部是纯函数/常量，不碰管道也不碰文件 —— 这样"协议行为"可以脱离 Windows 单测。
/// </summary>
public static class IpcProtocol
{
    /// <summary>
    /// 协议版本。任何不兼容的消息表改动都必须 +1（客户端据此降级为只读）。
    ///
    /// 2：M2b 增加写路径（ApplyChanges / ChangeApplied）、运行期切换（SelectPreset / SelectAppSet /
    ///    SwitchResult）与三个新事件（foreground_changed / preset_changed / config_applied）。
    /// 3：M3a 增加动作目录（GetActions / Actions）、试运行（TryRunAction / TryRunResult）与三个新事件
    ///    （actions_changed / action_failed / plugin_failed）；State 增加插件与动作统计。
    ///    版本 1 与 2 的客户端仍能连上，但会被降级为只读（只允许 Ping / GetState）。
    /// 3（追加，仍是 3）：热键录制（BeginHotkeyRecording / CancelHotkeyRecording / HotkeyRecording）
    ///    与事件 hotkey_recorded。这是**纯新增**：老客户端不发这些消息，行为一字不变，
    ///    所以不升版本号 —— 升了只会让还在跑的 M2b 界面莫名其妙变成只读。
    /// 4：M3b 增加全局「启用宏」开关（SetMacrosActive / MacrosActiveResult / 事件 macros_active），
    ///    State 增加 macrosActive。没有这个字段的老界面无法显示开关状态，所以这次必须升版本：
    ///    旧界面连上来会降级为只读（只允许 Ping / GetState），界面与引擎永远同包发布。
    /// </summary>
    public const int Version = 4;

    /// <summary>默认实例（profile = default）的管道名。</summary>
    public const string DefaultPipeName = "kmt-engine";

    /// <summary>单行 JSON 的字节上限：超过即视为坏帧，回错误但不断连。</summary>
    public const int MaxLineBytes = 1024 * 1024;

    /// <summary>并发连接上限；超过时新连接收到 ETooManyConnections 后被关闭。</summary>
    public const int MaxConnections = 8;

    /// <summary>每连接的待写队列上限。写不动的客户端会被断开，绝不阻塞引擎。</summary>
    public const int MaxPendingWrites = 4096;

    /// <summary>连接建立后必须在此时间内完成握手，否则断开（防止半开连接堆积）。</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 管道名与实例一一对应：默认 profile 用 <see cref="DefaultPipeName"/>，其它 profile 加后缀。
    /// 这样挂机（soak）/ 验收（acceptance）/ IPC 测试（ipc-test）可以并行运行，互不抢同一个管道。
    /// </summary>
    public static string PipeNameFor(string? profile) =>
        string.IsNullOrWhiteSpace(profile) || string.Equals(profile, "default", StringComparison.OrdinalIgnoreCase)
            ? DefaultPipeName
            : DefaultPipeName + "-" + profile.Trim();

    /// <summary>完整的管道路径（供人读日志与脚本拼装用）。</summary>
    public static string PipePathFor(string? profile) => @"\\.\pipe\" + PipeNameFor(profile);
}

/// <summary>握手结论：是否降级为只读，以及给客户端看的原因。</summary>
public readonly record struct HandshakeDecision(bool ReadOnly, string? Warning);

/// <summary>
/// 版本协商与"只读模式下允许哪些消息"的纯策略。
///
/// 为什么不匹配时还要继续服务：客户端版本偏旧/偏新时，把连接直接掐掉会让界面显示"引擎挂了"，
/// 而引擎其实活得好好的（M1 的核心价值就是"引擎必须活着"）。所以降级为只读并明确告知：
/// 只有 Ping / GetState 这类只读消息放行，其余一律回 EProtocolVersionMismatch。
///
/// 注意写路径（ApplyChanges）与运行期切换（SelectPreset / SelectAppSet）都在只读模式下**不放行**：
/// 老客户端不知道 v3 的两层结构，让它提交整档文档等于用旧模型覆盖新配置。
/// </summary>
public static class IpcHandshake
{
    public static HandshakeDecision Evaluate(int clientProtocolVersion)
    {
        if (clientProtocolVersion == IpcProtocol.Version) return new HandshakeDecision(false, null);

        string direction = clientProtocolVersion < IpcProtocol.Version ? "低于" : "高于";
        return new HandshakeDecision(true,
            $"客户端协议版本 {clientProtocolVersion} {direction}引擎的 {IpcProtocol.Version}：本次连接降级为只读，" +
            "只允许 Ping 与 GetState");
    }

    /// <summary>只读连接（版本不匹配）下允许的消息类型白名单。</summary>
    public static bool IsAllowedWhenReadOnly(string type) =>
        type is IpcMessageTypes.Ping or IpcMessageTypes.GetState or IpcMessageTypes.Hello;
}

/// <summary>消息类型名（协议里的 <c>type</c> 字段取值）。</summary>
public static class IpcMessageTypes
{
    public const string Hello = "Hello";
    public const string HelloAck = "HelloAck";
    public const string Ping = "Ping";
    public const string Pong = "Pong";
    public const string GetState = "GetState";
    public const string State = "State";
    public const string ReloadFromDisk = "ReloadFromDisk";
    public const string ReloadResult = "ReloadResult";
    public const string ApplyChanges = "ApplyChanges";
    public const string ChangeApplied = "ChangeApplied";
    public const string SelectPreset = "SelectPreset";
    public const string SelectAppSet = "SelectAppSet";
    public const string SwitchResult = "SwitchResult";
    public const string GetActions = "GetActions";
    public const string Actions = "Actions";
    public const string TryRunAction = "TryRunAction";
    public const string TryRunResult = "TryRunResult";

    /// <summary>设置全局「启用宏」开关（M3b，C→S）与它的应答（S→C）。只改运行期状态、不写配置。</summary>
    public const string SetMacrosActive = "SetMacrosActive";
    public const string MacrosActiveResult = "MacrosActiveResult";
    public const string BeginHotkeyRecording = "BeginHotkeyRecording";
    public const string CancelHotkeyRecording = "CancelHotkeyRecording";
    public const string HotkeyRecording = "HotkeyRecording";
    public const string Subscribe = "Subscribe";
    public const string Subscribed = "Subscribed";
    public const string Event = "Event";
    public const string Shutdown = "Shutdown";
    public const string ShutdownAck = "ShutdownAck";
    public const string EngineStopping = "EngineStopping";
    public const string Error = "Error";
}

/// <summary>事件类型名（<c>Event.kind</c> 的取值）。</summary>
public static class IpcEventKinds
{
    public const string Trigger = "trigger";
    public const string HookReinstalled = "hook_reinstalled";
    public const string ConfigReloaded = "config_reloaded";
    public const string SlowCallback = "slow_callback";
    public const string EngineStopping = "engine_stopping";

    /// <summary>前台进程变了（界面状态条据此刷新"当前软件 → 应用套"）。</summary>
    public const string ForegroundChanged = "foreground_changed";

    /// <summary>顶层宏配置被切换（界面下拉框/托盘菜单/其它客户端）。</summary>
    public const string PresetChanged = "preset_changed";

    /// <summary>配置被应用（整档替换成功；附带改动清单，与引擎日志的 CONFIG_APPLIED 同源）。</summary>
    public const string ConfigApplied = "config_applied";

    /// <summary>应用套被切换（自动跟随前台、或手动锁定/恢复自动）。</summary>
    public const string AppSetSwitched = "appset_switched";

    /// <summary>全局「启用宏」开关被切换（热键 / 界面勾选框 / 托盘菜单任一处改的都会广播这一条）。</summary>
    public const string MacrosActiveChanged = "macros_active";

    /// <summary>动作目录变了（插件加载完成 / 配置重载后重新编译）。界面据此重新拉目录。</summary>
    public const string ActionsChanged = "actions_changed";

    /// <summary>动作执行失败（校验不通过 / 抛异常 / 超时 / 插件已熔断）。</summary>
    public const string ActionFailed = "action_failed";

    /// <summary>插件加载失败（版本不匹配 / 不是 .NET 程序集 / 构造抛异常）。</summary>
    public const string PluginFailed = "plugin_failed";

    /// <summary>一段热键录制结束（录到了 / 取消 / 超时 / 只按了修饰键）。详见 <see cref="HotkeyRecordingReasons"/>。</summary>
    public const string HotkeyRecorded = "hotkey_recorded";
}

/// <summary>
/// <c>hotkey_recorded</c> 事件里 <c>reason</c> 字段的取值。
/// 与 <c>Kmt.Core.Input.HotkeyRecordingEnd</c> 一一对应 —— Contracts 是最底层，不能引用 Core，
/// 所以这里用字符串常量把"两个进程/两层之间传递的结论"钉住。
/// </summary>
public static class HotkeyRecordingReasons
{
    /// <summary>录到一段可用的热键（全部松开时结束），<c>text</c> 就是结果。</summary>
    public const string Completed = "completed";

    /// <summary>用户按了 Esc：取消，没有结果（Esc 不会是热键的一部分）。</summary>
    public const string Cancelled = "cancelled";

    /// <summary>超时（一直没人按键，或整段拖得太久）：没有结果，屏蔽随之解除。</summary>
    public const string TimedOut = "timeout";

    /// <summary>只按了修饰键就全部松开 —— 那不是一段可用的热键（没有可触发的普通键）。</summary>
    public const string ModifiersOnly = "modifiersOnly";
}

/// <summary>错误码。语义与客户端应对见 docs/M2-IPC.md 第六节。</summary>
public static class IpcErrorCodes
{
    public const string NotHandshaken = "ENotHandshaken";
    public const string ProtocolVersionMismatch = "EProtocolVersionMismatch";
    public const string BadFrame = "EBadFrame";
    public const string UnknownMessage = "EUnknownMessage";
    public const string BadRequest = "EBadRequest";
    public const string TooManyConnections = "ETooManyConnections";
    public const string Unavailable = "EUnavailable";
    public const string Internal = "EInternal";

    /// <summary>提交的文档版本不是当前版本（或无法解析）：拒绝写入，磁盘保持原样。</summary>
    public const string InvalidConfig = "EInvalidConfig";

    /// <summary>baseRevision 与引擎当前 revision 不一致：说明磁盘已被别人改过，客户端应重新拉取状态再改。</summary>
    public const string StaleRevision = "EStaleRevision";

    /// <summary>引用了不存在的顶层配置 / 应用套 id。</summary>
    public const string NotFound = "ENotFound";

    /// <summary>连接是只读的（协议版本不匹配），写消息被拒。</summary>
    public const string ReadOnly = "EReadOnly";

    /// <summary>落盘失败（磁盘满/权限/被占用）：内存与磁盘都保持原样。</summary>
    public const string WriteFailed = "EWriteFailed";

    /// <summary>请求里引用的动作 id 不在当前动作目录里（插件未安装 / 未加载 / 已被删）。</summary>
    public const string UnknownAction = "EUnknownAction";

    /// <summary>该动作不允许试运行（<c>AllowTryRun=false</c>，例如会真的启动程序的动作）。</summary>
    public const string TryRunNotAllowed = "ETryRunNotAllowed";

    /// <summary>该错误是否会随后关闭连接（客户端据此决定要不要重连）。</summary>
    public static bool IsFatal(string code) => code is TooManyConnections or Internal;
}
