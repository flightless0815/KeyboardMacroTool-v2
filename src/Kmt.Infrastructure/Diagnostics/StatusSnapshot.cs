using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Buffers;

namespace Kmt.Infrastructure.Diagnostics;

/// <summary>
/// 运行状态快照。引擎每隔几秒原子写一次，<c>--report</c>、压测工具与挂机验收都读它。
/// 这是 M1 的"证据"载体：没有它就无法区分"没人按键"和"钩子已经死了"。
/// 放在基础设施层，是因为它既是引擎的产出，也是外部工具（压测/验收）的输入契约。
/// </summary>
public sealed class StatusSnapshot
{
    public const string DefaultFileName = "status.json";

    [JsonPropertyName("profile")] public string Profile { get; set; } = "default";
    [JsonPropertyName("engineVersion")] public string EngineVersion { get; set; } = "";
    [JsonPropertyName("processId")] public int ProcessId { get; set; }
    [JsonPropertyName("startedAt")] public DateTimeOffset StartedAt { get; set; }
    [JsonPropertyName("writtenAt")] public DateTimeOffset WrittenAt { get; set; }
    [JsonPropertyName("uptimeSeconds")] public double UptimeSeconds { get; set; }

    [JsonPropertyName("configPath")] public string ConfigPath { get; set; } = "";
    [JsonPropertyName("configSource")] public string? ConfigSource { get; set; }
    [JsonPropertyName("configMigratedFromLegacy")] public bool ConfigMigratedFromLegacy { get; set; }
    [JsonPropertyName("configHealthy")] public bool ConfigHealthy { get; set; }
    [JsonPropertyName("configError")] public string? ConfigError { get; set; }
    [JsonPropertyName("macroCount")] public int MacroCount { get; set; }
    [JsonPropertyName("compiledMacroCount")] public int CompiledMacroCount { get; set; }
    [JsonPropertyName("configWarnings")] public List<string> ConfigWarnings { get; set; } = new();

    [JsonPropertyName("hookInstalled")] public bool HookInstalled { get; set; }
    [JsonPropertyName("hookInstalls")] public long HookInstalls { get; set; }
    [JsonPropertyName("hookReinstalls")] public long HookReinstalls { get; set; }

    /// <summary>计划内重装（输入桌面回来 / 系统恢复 / 手动请求）—— 不计入 <see cref="HookReinstalls"/>（0.1.5）。</summary>
    [JsonPropertyName("hookPlannedReinstalls")] public long HookPlannedReinstalls { get; set; }
    [JsonPropertyName("millisecondsSinceLastHookEvent")] public long MillisecondsSinceLastHookEvent { get; set; }
    [JsonPropertyName("millisecondsSinceLastRawInput")] public long MillisecondsSinceLastRawInput { get; set; }

    [JsonPropertyName("keyEvents")] public long KeyEvents { get; set; }
    [JsonPropertyName("callbacks")] public long Callbacks { get; set; }
    [JsonPropertyName("triggersFired")] public long TriggersFired { get; set; }
    [JsonPropertyName("swallowedKeys")] public long SwallowedKeys { get; set; }
    [JsonPropertyName("rawInputEvents")] public long RawInputEvents { get; set; }
    [JsonPropertyName("configReloads")] public long ConfigReloads { get; set; }
    [JsonPropertyName("pluginLoadFailures")] public long PluginLoadFailures { get; set; }

    /// <summary>可用动作个数（动作目录，M3a）。0 表示没有装动作插件 —— 界面据此提示"参数暂不可编辑"。</summary>
    [JsonPropertyName("actionCount")] public int ActionCount { get; set; }

    /// <summary>加载成功的插件个数。</summary>
    [JsonPropertyName("pluginCount")] public int PluginCount { get; set; }

    /// <summary>加载失败的插件个数（版本不匹配 / 不是 .NET 程序集 / 构造抛异常）。</summary>
    [JsonPropertyName("pluginFailureCount")] public int PluginFailureCount { get; set; }

    /// <summary>插件目录（引擎实际扫的那一个，可能由 --plugins-dir 指定）。</summary>
    [JsonPropertyName("pluginsDirectory")] public string PluginsDirectory { get; set; } = "";
    [JsonPropertyName("maxCallbackMicros")] public double MaxCallbackMicros { get; set; }
    [JsonPropertyName("callbackBuckets")] public long[] CallbackBuckets { get; set; } = Array.Empty<long>();
    [JsonPropertyName("slowCallbacks")] public long SlowCallbacks { get; set; }
    [JsonPropertyName("stateResets")] public long StateResets { get; set; }

    /// <summary>
    /// 0.2.0（S6）：`stateResets` 的拆分。旧字段继续等于两者之和，判读口径从此可以分开：
    /// "切套"是正常现象（Alt+Tab 一次就可能发生），"输入状态失效"才是异常信号。
    /// </summary>
    [JsonPropertyName("stateResetsByInvalidation")] public long StateResetsByInvalidation { get; set; }

    /// <summary>切换应用套导致的按下集合清空次数（正常现象）。</summary>
    [JsonPropertyName("stateResetsByAppSetSwitch")] public long StateResetsByAppSetSwitch { get; set; }

    /// <summary>回放注入失败次数（S7）。非 0 说明有键可能被卡住过 —— 0.1.5 这类失败直接抛，没人看得见。</summary>
    [JsonPropertyName("injectionFailures")] public long InjectionFailures { get; set; }

    /// <summary>输入桌面探测不可用（打不开/取不到名字）的次数（S4）：这类拍既不判定也不抑制。</summary>
    [JsonPropertyName("inputDesktopUnknown")] public long InputDesktopUnknown { get; set; }

    /// <summary>输入线程因异常被重建的次数（S3）。0.1.5 里一次异常就是整场没有热键。</summary>
    [JsonPropertyName("inputThreadRebuilds")] public long InputThreadRebuilds { get; set; }
    [JsonPropertyName("inputThreadFaults")] public long InputThreadFaults { get; set; }
    [JsonPropertyName("matchRejections")] public long MatchRejections { get; set; }
    [JsonPropertyName("keyUpsWithoutDown")] public long KeyUpsWithoutDown { get; set; }
    [JsonPropertyName("livenessRacesIgnored")] public long LivenessRacesIgnored { get; set; }

    /// <summary>Raw 领先、事件数够，但分歧只持续了一次突发 → 不重装的次数（真机 5 次误判的形状）。</summary>
    [JsonPropertyName("livenessBriefIgnored")] public long LivenessBriefIgnored { get; set; }

    /// <summary>输入不在我们的桌面上（锁屏 / UAC / 会话切换）→ 不做存活判定的次数。</summary>
    [JsonPropertyName("livenessSessionIgnored")] public long LivenessSessionIgnored { get; set; }

    /// <summary>输入桌面离开我们这边的次数（锁屏 / UAC / 会话切换）。</summary>
    [JsonPropertyName("inputDesktopAway")] public long InputDesktopAway { get; set; }

    /// <summary>输入桌面回来时主动重装钩子的次数（离开够久才算）。</summary>
    [JsonPropertyName("inputDesktopReturns")] public long InputDesktopReturns { get; set; }

    [JsonPropertyName("rawEventsWithoutVKey")] public long RawEventsWithoutVKey { get; set; }
    [JsonPropertyName("acceptInjectedInput")] public bool AcceptInjectedInput { get; set; }
    [JsonPropertyName("allowSwallow")] public bool AllowSwallow { get; set; }

    /// <summary>
    /// 全局「启用宏」开关的当前状态（M3b）。**只是运行期状态**：false 表示所有宏暂停判定
    /// （只有引擎原生的 `toggle_all` 那条热键仍然有效），重启引擎后恢复 true。
    /// </summary>
    [JsonPropertyName("macrosActive")] public bool MacrosActive { get; set; } = true;

    /// <summary>是否以 <c>--no-hook</c> 启动（IPC 测试实例：只做配置与 IPC，不装钩子）。</summary>
    [JsonPropertyName("noHook")] public bool NoHook { get; set; }

    /// <summary>IPC 管道服务端：当前连接数、订阅者数、累计错误数（0 表示没启动或没人连）。</summary>
    [JsonPropertyName("ipcConnections")] public int IpcConnections { get; set; }
    [JsonPropertyName("ipcSubscribers")] public int IpcSubscribers { get; set; }
    [JsonPropertyName("ipcErrors")] public long IpcErrors { get; set; }

    /// <summary>v3 两层模型与前台探测的即时状态。</summary>
    [JsonPropertyName("activePresetId")] public string ActivePresetId { get; set; } = "";
    [JsonPropertyName("activePresetName")] public string ActivePresetName { get; set; } = "";
    [JsonPropertyName("activeAppSetId")] public string ActiveAppSetId { get; set; } = "";
    [JsonPropertyName("activeAppSetName")] public string ActiveAppSetName { get; set; } = "";
    [JsonPropertyName("appSetLocked")] public bool AppSetLocked { get; set; }
    [JsonPropertyName("appSetCount")] public int AppSetCount { get; set; }
    [JsonPropertyName("foregroundProcess")] public string ForegroundProcess { get; set; } = "";

    [JsonPropertyName("lastError")] public string? LastError { get; set; }

    // ---- 内存与 GC（0.1.5）：判读"内存慢慢涨"的唯一依据，见 ProcessMetrics 的说明 ----
    [JsonPropertyName("workingSetBytes")] public long WorkingSetBytes { get; set; }
    [JsonPropertyName("privateBytes")] public long PrivateBytes { get; set; }
    [JsonPropertyName("gcHeapCommittedBytes")] public long GcHeapCommittedBytes { get; set; }
    [JsonPropertyName("gcHeapLiveBytes")] public long GcHeapLiveBytes { get; set; }
    [JsonPropertyName("lohBytes")] public long LohBytes { get; set; }
    [JsonPropertyName("gen0Collections")] public int Gen0Collections { get; set; }
    [JsonPropertyName("gen1Collections")] public int Gen1Collections { get; set; }
    [JsonPropertyName("gen2Collections")] public int Gen2Collections { get; set; }
    [JsonPropertyName("threadCount")] public int ThreadCount { get; set; }

    // ---- 日志队列（0.1.5）：队列有 4 MB 字节预算（硬上限 5 MB），超预算丢行并计数 ----
    [JsonPropertyName("logQueueBytes")] public long LogQueueBytes { get; set; }
    [JsonPropertyName("logDroppedMessages")] public long LogDroppedMessages { get; set; }

    // ---- 日志清理（0.2.1 本地增量）：引擎只统计自己那份 engine-*.log ----
    // 界面自己那份（app-*.log）由界面自己扫描并在「高级 / 诊断」里显示，两个进程各清各的前缀。

    /// <summary>本前缀当前的文件个数。</summary>
    [JsonPropertyName("logFiles")] public int LogFiles { get; set; }

    /// <summary>本前缀当前占用的字节数。</summary>
    [JsonPropertyName("logBytes")] public long LogBytes { get; set; }

    /// <summary>上次清理的时间（ISO 8601）；从未清理过为 null。</summary>
    [JsonPropertyName("logLastCleanupAt")] public string? LogLastCleanupAt { get; set; }

    /// <summary>上次清理删掉的文件个数。</summary>
    [JsonPropertyName("logLastCleanupDeleted")] public int LogLastCleanupDeleted { get; set; }

    /// <summary>上次清理释放的字节数。</summary>
    [JsonPropertyName("logLastCleanupFreedBytes")] public long LogLastCleanupFreedBytes { get; set; }

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static StatusSnapshot FromCounters(
        string profile,
        string engineVersion,
        DateTimeOffset startedAt,
        CounterSnapshot counters,
        ProcessMetrics metrics,
        long logQueueBytes,
        long logDroppedMessages,
        bool hookInstalled,
        string configPath,
        string? configSource,
        bool configMigrated,
        bool configHealthy,
        string? configError,
        int macroCount,
        int compiledMacroCount,
        IReadOnlyList<string> warnings,
        bool acceptInjectedInput,
        bool allowSwallow,
        string? lastError) => new()
        {
            Profile = profile,
            EngineVersion = engineVersion,
            ProcessId = Environment.ProcessId,
            StartedAt = startedAt,
            WrittenAt = DateTimeOffset.Now,
            UptimeSeconds = Math.Round(counters.Uptime.TotalSeconds, 1),
            ConfigPath = configPath,
            ConfigSource = configSource,
            ConfigMigratedFromLegacy = configMigrated,
            ConfigHealthy = configHealthy,
            ConfigError = configError,
            MacroCount = macroCount,
            CompiledMacroCount = compiledMacroCount,
            ConfigWarnings = warnings.ToList(),
            HookInstalled = hookInstalled,
            HookInstalls = counters.HookInstalls,
            HookReinstalls = counters.HookReinstalls,
            HookPlannedReinstalls = counters.HookPlannedReinstalls,
            MillisecondsSinceLastHookEvent = counters.MillisecondsSinceLastHookEvent,
            MillisecondsSinceLastRawInput = counters.MillisecondsSinceLastRawInput,
            KeyEvents = counters.KeyEvents,
            Callbacks = counters.Callbacks,
            TriggersFired = counters.TriggersFired,
            SwallowedKeys = counters.SwallowedKeys,
            RawInputEvents = counters.RawInputEvents,
            ConfigReloads = counters.ConfigReloads,
            PluginLoadFailures = counters.PluginLoadFailures,
            MaxCallbackMicros = Math.Round(counters.MaxCallbackMicros, 1),
            CallbackBuckets = counters.CallbackBuckets,
            SlowCallbacks = counters.SlowCallbacks,
            StateResets = counters.StateResets,
            StateResetsByInvalidation = counters.StateResetsByInvalidation,
            StateResetsByAppSetSwitch = counters.StateResetsByAppSetSwitch,
            InjectionFailures = counters.InjectionFailures,
            InputDesktopUnknown = counters.InputDesktopUnknown,
            InputThreadRebuilds = counters.InputThreadRebuilds,
            InputThreadFaults = counters.InputThreadFaults,
            MatchRejections = counters.MatchRejections,
            KeyUpsWithoutDown = counters.KeyUpsWithoutDown,
            LivenessRacesIgnored = counters.LivenessRacesIgnored,
            LivenessBriefIgnored = counters.LivenessBriefIgnored,
            LivenessSessionIgnored = counters.LivenessSessionIgnored,
            InputDesktopAway = counters.InputDesktopAway,
            InputDesktopReturns = counters.InputDesktopReturns,
            WorkingSetBytes = metrics.WorkingSetBytes,
            PrivateBytes = metrics.PrivateBytes,
            GcHeapCommittedBytes = metrics.GcHeapCommittedBytes,
            GcHeapLiveBytes = metrics.GcHeapLiveBytes,
            LohBytes = metrics.LohBytes,
            Gen0Collections = metrics.Gen0Collections,
            Gen1Collections = metrics.Gen1Collections,
            Gen2Collections = metrics.Gen2Collections,
            ThreadCount = metrics.ThreadCount,
            LogQueueBytes = logQueueBytes,
            LogDroppedMessages = logDroppedMessages,
            RawEventsWithoutVKey = counters.RawEventsWithoutVKey,
            AcceptInjectedInput = acceptInjectedInput,
            AllowSwallow = allowSwallow,
            LastError = lastError,
        };

    /// <summary>
    /// 每个线程一个复用缓冲（R1，0.2.0）：0.1.5 每次都 JsonSerializer.Serialize 出一整个字符串
    /// 再交给 File.WriteAllText（等价于再转一遍 UTF-8），一天 17280 次。改成直接写 UTF-8 字节，
    /// 仍然保留 temp + 原子改名（崩溃不会写坏）。
    /// </summary>
    [ThreadStatic]
    private static System.Buffers.ArrayBufferWriter<byte>? _saveBuffer;

    public void Save(string path)
    {
        string tempPath = path + ".tmp";

        System.Buffers.ArrayBufferWriter<byte> buffer = _saveBuffer ??= new System.Buffers.ArrayBufferWriter<byte>(64 * 1024);
        buffer.Clear();

        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            JsonSerializer.Serialize(writer, this, WriteOptions);
        }

        File.WriteAllBytes(tempPath, buffer.WrittenSpan.ToArray());
        File.Move(tempPath, path, overwrite: true);
    }

    public static StatusSnapshot? TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<StatusSnapshot>(File.ReadAllText(path), ReadOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>人类可读的运行摘要，供 <c>--report</c> 输出与挂机验收判读。</summary>
    public string ToReport()
    {
        var builder = new System.Text.StringBuilder();
        builder.AppendLine("===== KMT 引擎运行摘要 =====");
        builder.AppendLine($"实例            : {Profile}   进程 {ProcessId}");
        builder.AppendLine($"引擎版本        : {EngineVersion}");
        builder.AppendLine($"启动时间        : {StartedAt:yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine($"快照时间        : {WrittenAt:yyyy-MM-dd HH:mm:ss zzz}（已运行 {UptimeSeconds:F0} 秒）");
        builder.AppendLine();
        builder.AppendLine($"配置来源        : {ConfigSource ?? "(尚未创建，使用空配置)"}");
        builder.AppendLine($"配置健康        : {(ConfigHealthy ? "是" : "否 —— 引擎处于只读模式，不会覆写配置")}");
        if (!string.IsNullOrEmpty(ConfigError)) builder.AppendLine($"配置错误        : {ConfigError}");
        if (ConfigMigratedFromLegacy) builder.AppendLine("配置迁移        : 本次从旧格式 macros.json 迁移（旧文件未被改写）");
        builder.AppendLine($"宏总数/可用     : {MacroCount} / {CompiledMacroCount}");
        builder.AppendLine($"动作/插件       : {(ActionCount == 0 ? "0 个动作（未装动作插件：宏只触发不执行）" : $"{ActionCount} 个动作 · {PluginCount} 个插件{(PluginFailureCount > 0 ? $"（{PluginFailureCount} 个加载失败）" : "")}")}");
        if (!string.IsNullOrEmpty(PluginsDirectory)) builder.AppendLine($"插件目录        : {PluginsDirectory}");
        builder.AppendLine($"顶层预设        : {ActivePresetName}{(string.IsNullOrEmpty(ActivePresetId) ? "" : $"（{ActivePresetId}）")}");
        builder.AppendLine($"应用套          : {ActiveAppSetName}（共 {AppSetCount} 个；{(AppSetLocked ? "手动锁定" : "自动")}）");
        builder.AppendLine($"前台进程        : {(string.IsNullOrEmpty(ForegroundProcess) ? "(未知)" : ForegroundProcess)}");
        builder.AppendLine($"全局宏开关      : {(MacrosActive ? "启用" : "暂停 —— 所有宏停止判定，只有「切换全局宏开关」那条热键仍然有效（只在本会话内有效，重启恢复启用）")}");
        if (ConfigWarnings.Count > 0)
        {
            builder.AppendLine($"配置告警        : {ConfigWarnings.Count} 条");
            foreach (string warning in ConfigWarnings.Take(10)) builder.AppendLine($"                  - {warning}");
        }
        builder.AppendLine();
        builder.AppendLine($"钩子已安装      : {(HookInstalled ? "是" : (NoHook ? "否 —— 无钩子（IPC 测试：--no-hook 实例，只做配置与 IPC）" : "否"))}");
        builder.AppendLine($"钩子安装/重装   : {HookInstalls} / {HookReinstalls}（另有计划内重装 {HookPlannedReinstalls}：桌面回来/系统恢复/手动请求）");
        builder.AppendLine($"距上次钩子事件  : {FormatAge(MillisecondsSinceLastHookEvent)}");
        builder.AppendLine($"距上次RawInput  : {FormatAge(MillisecondsSinceLastRawInput)}");
        builder.AppendLine();
        builder.AppendLine($"按键事件        : {KeyEvents}");
        builder.AppendLine($"回调次数        : {Callbacks}");
        builder.AppendLine($"触发次数        : {TriggersFired}");
        builder.AppendLine($"吞键次数        : {SwallowedKeys}");
        builder.AppendLine($"Raw Input 事件  : {RawInputEvents}{DescribeRawInputComparison()}");
        builder.AppendLine($"配置重载        : {ConfigReloads}");
        builder.AppendLine($"插件加载失败    : {PluginLoadFailures}");
        builder.AppendLine($"最长回调耗时    : {MaxCallbackMicros:F0} 微秒");
        builder.AppendLine($"回调 p50 上界   : {FormatPercentile(0.50)}");
        builder.AppendLine($"回调 p99 上界   : {FormatPercentile(0.99)}");
        builder.AppendLine($"慢回调次数      : {SlowCallbacks}");
        builder.AppendLine($"输入状态重置    : {StateResets}（切套 {StateResetsByAppSetSwitch} / 钩子重装等 {StateResetsByInvalidation}）");
        builder.AppendLine($"回放注入失败    : {InjectionFailures}（非 0 说明有键可能被卡住过；0.1.5 这类失败直接抛）");
        builder.AppendLine($"输入线程故障    : {InputThreadFaults}");
        builder.AppendLine($"判定被集合污染： {MatchRejections}（触发键已按下，但按下集合里混入了额外按键）");
        builder.AppendLine($"无对应按下的释放:{KeyUpsWithoutDown}（事件流失去同步的信号，应保持 0）");
        builder.AppendLine($"看门狗误判抑制  : {LivenessRacesIgnored}（空闲后首次按键时 Raw 先于钩子到达；证据不足故不重装，属正常）");
        builder.AppendLine($"看门狗突发抑制  : {LivenessBriefIgnored}（Raw 领先、事件够，但分歧只持续一次突发 → 不重装，属正常）");
        builder.AppendLine($"看门狗会话抑制  : {LivenessSessionIgnored}（输入不在我们的桌面上：锁屏/UAC/会话切换，不做判定）");
        builder.AppendLine($"输入桌面离开/回来: {InputDesktopAway} / {InputDesktopReturns}（回来时主动重装钩子 —— 离开期间可能被系统摘掉）");
        builder.AppendLine($"Raw 无映射报文  : {RawEventsWithoutVKey}（vk=0x00/0xFF 的报文，钩子不可能看到，不参与存活判定）");
        builder.AppendLine($"接受注入按键    : {(AcceptInjectedInput ? "是（压测模式）" : "否")}");
        builder.AppendLine($"IPC 管道        : 连接 {IpcConnections}、订阅者 {IpcSubscribers}、错误 {IpcErrors}" +
                           (NoHook ? "（--no-hook 实例）" : ""));
        builder.AppendLine($"允许吞键        : {(AllowSwallow ? "是" : "否（M1 默认；无动作时不吞键）")}");
        builder.AppendLine();
        builder.AppendLine($"工作集 / 私有   : {FormatMb(WorkingSetBytes)} / {FormatMb(PrivateBytes)}（工作集含共享程序集页，判读增长看私有）");
        builder.AppendLine($"GC 堆已提交/活动: {FormatMb(GcHeapCommittedBytes)} / {FormatMb(GcHeapLiveBytes)}（LOH {FormatMb(LohBytes)}）");
        builder.AppendLine($"GC 回收次数     : Gen0 {Gen0Collections} · Gen1 {Gen1Collections} · Gen2 {Gen2Collections}");
        builder.AppendLine($"线程数          : {ThreadCount}");
        builder.AppendLine($"日志队列        : {LogQueueBytes / 1024.0:F1} KB（预算 4 MB；硬上限 5 MB），已丢弃 {LogDroppedMessages} 行");
        if (!string.IsNullOrEmpty(LastError)) builder.AppendLine($"最近错误        : {LastError}");
        builder.AppendLine();
        builder.AppendLine("判读提示：");
        builder.AppendLine("  - 『钩子重装』应为 0；若不为 0，说明钩子曾被系统摘除并被看门狗救回，详见日志中的 HOOK_REINSTALLED 行。");
        builder.AppendLine("  - 『计划内重装』不算问题（也不计入上面的『钩子重装』）：锁屏/UAC 回来、系统从睡眠恢复、");
        builder.AppendLine("    或有人手动请求时会主动重装一次，日志里是 HOOK_REINSTALLED_PLANNED。");
        builder.AppendLine("  - 内存看『私有』：达标线是 24 小时增量 < 5 MB 且曲线收敛（工作集含共享程序集页，只作参考）。");
        builder.AppendLine("  - 『GC 堆已提交』长期上涨而『活动』平稳 = 堆棘轮/碎片（分配 churn 造成，正常）；");
        builder.AppendLine("    两者同步上涨才可能是对象被真的持有（泄漏）—— 这时看日志里谁在周期性分配。");
        builder.AppendLine("  - 『GC 已提交』若等于『活动』且 Gen0 还是 0，说明进程还没发生过任何 GC（0.2.0 实机观测：");
        builder.AppendLine("    启动 8 秒后两者都是 0，而活动堆已 3.3 MB）—— 此时以『活动』为准，等第一次 GC 后才会分开。");
        builder.AppendLine("  - 『看门狗误判抑制』不为 0 是正常的：空闲后第一次按键时 Raw Input 可能先于钩子回调到达，");
        builder.AppendLine("    此时钩子静默但 Raw 事件不足 3 个，判定证据不足，只有连续证据才重装。");
        builder.AppendLine("  - 『看门狗突发抑制』不为 0 同样是正常的：回到电脑前的头几个键会形成一次突发（200–500 ms），");
        builder.AppendLine("    而判定要求分歧持续 ≥1500 ms —— 真死的钩子会在用户继续打字时自然越过这条线。");
        builder.AppendLine("  - 『看门狗会话抑制』是锁屏/UAC/会话切换期间的正常抑制：那段时间输入不会送给普通桌面的钩子。");
        builder.AppendLine("    这类事件的成因判读看日志里的 HOOK_DROP_CONTEXT 行（输入桌面、本地/远程、分歧时长）。");
        builder.AppendLine("  - 『距上次RawInput』明显小于『距上次钩子事件』且差值超过阈值时，说明钩子可能已被摘除。");
        builder.AppendLine("  - 『慢回调』应为 0，『回调 p99 上界』应远小于 1000 微秒。");
        return builder.ToString();
    }

    private static string FormatAge(long milliseconds) =>
        milliseconds < 0 ? "(尚无记录)" : $"{milliseconds} ms 前";

    /// <summary>字节 → 人类可读的 MB（判读只看量级，一位小数足够）。</summary>
    /// <summary>
    /// 字节数 → 人类可读。**0 是一个真实的值**（例如首次 GC 之前的 LOH），只有 -1 表示取不到 ——
    /// 0.2.0 之前把 0 也印成"(未知)"，于是"--report"里会出现"LOH (未知)"这种自相矛盾的判读。
    /// </summary>
    private static string FormatMb(long bytes) => bytes < 0 ? "(未知)" : $"{bytes / 1024.0 / 1024.0:F1} MB";

    /// <summary>
    /// 说明钩子事件数与 Raw Input 事件数的关系。方向很重要：
    ///   Raw Input 多于钩子 → 钩子漏看了事件（危险，说明钩子失明）；
    ///   钩子多于 Raw Input → Raw Input 少计（无害：它只用于存活探测，不参与判定）。
    /// </summary>
    private string DescribeRawInputComparison()
    {
        long difference = KeyEvents - RawInputEvents;
        if (difference == 0) return "（与钩子事件数一致：钩子未漏看任何事件）";
        if (difference > 0) return $"（比钩子事件少 {difference}：Raw Input 少计属正常，它只用于存活探测；只有反过来才说明钩子漏看）";
        return $"（比钩子事件多 {-difference}：说明钩子漏看了事件，需要排查）";
    }

    private string FormatPercentile(double percentile)
    {
        if (CallbackBuckets.Length == 0 || CallbackBuckets.Sum() <= 0) return "(暂无回调)";
        double micros = RuntimeCounters.EstimatePercentileMicros(CallbackBuckets, percentile);
        return micros < 0 ? "超过 5000 微秒" : $"≤ {micros:F0} 微秒";
    }
}
