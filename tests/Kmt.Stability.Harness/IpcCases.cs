using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kmt.Contracts;
using Kmt.Contracts.Actions;
using Kmt.Core.Config;
using Kmt.Infrastructure.Diagnostics;
using Kmt.Infrastructure.Ipc;

namespace Kmt.Stability.Harness;

/// <summary>
/// IPC 端到端验收（M2a）。用例与判据逐条对应 docs/M2-IPC.md 第十节。
///
/// 这些用例全部针对一个以 <c>--no-hook</c> 启动的实例（不装键盘钩子、独立 profile），
/// 因此可以在挂机实例照常运行时执行，不会污染挂机证据。
/// </summary>
internal static class IpcCases
{
    /// <summary>
    /// 用例顺序**有意义**：`shutdown` 会把引擎停掉，所以它必须是最后一个。
    /// （这条规则是被真实事故换来的：`write` 一开始被排在 `shutdown` 之后，于是它连不上引擎、
    /// 报成 Connect 超时，看起来像写路径坏了。）
    /// </summary>
    public static readonly string[] AllCases =
    {
        "protocol", "handshake", "version-mismatch", "getstate", "reload", "subscribe", "bad-frame", "acl", "no-hook",
        "write", "shutdown",
    };

    public static int Run(string configDirectory, string profile, string? onlyCase, int timeoutSeconds)
    {
        var cases = onlyCase is null ? AllCases : new[] { onlyCase };
        foreach (string name in cases)
        {
            if (!AllCases.Contains(name))
            {
                Console.WriteLine($"未知用例：{name}（可用：{string.Join(", ", AllCases)}）");
                return 2;
            }
        }

        int failures = 0;
        var failedCases = new List<string>();
        var blockedByEnvironment = new List<string>();

        foreach (string name in cases)
        {
            Console.WriteLine();
            Console.WriteLine($"===== ipc / {name} =====");
            try
            {
                bool ok = name switch
                {
                    // 进程内（匿名管道，受限上下文也能跑）：验证协议与分派本身
                    "protocol" => Protocol(configDirectory, profile, timeoutSeconds),
                    "handshake" => Handshake(configDirectory, profile, timeoutSeconds),
                    "version-mismatch" => VersionMismatch(configDirectory, profile, timeoutSeconds),
                    "getstate" => GetState(configDirectory, profile, timeoutSeconds),
                    "reload" => Reload(configDirectory, profile, timeoutSeconds),
                    "subscribe" => Subscribe(configDirectory, profile, timeoutSeconds),
                    "bad-frame" => BadFrame(configDirectory, profile, timeoutSeconds),
                    "acl" => Acl(configDirectory, profile),
                    "no-hook" => NoHook(configDirectory, profile),
                    "shutdown" => Shutdown(configDirectory, profile, timeoutSeconds),
                    "write" => Write(configDirectory, profile, timeoutSeconds),
                    _ => false,
                };

                if (!ok)
                {
                    failures++;
                    failedCases.Add(name);
                }
            }
            catch (UnauthorizedAccessException)
            {
                // 受限环境（沙箱/AppContainer 类令牌）会拒绝对命名管道的客户端连接 —— 这不是代码问题，
                // 也不能当"通过"。单独归类，最后判为"结论无效"，并告诉使用者该在哪跑。
                Console.WriteLine("  [环境受限] 连接命名管道被系统拒绝（访问被拒）。");
                Console.WriteLine("             本进程上下文不允许作为命名管道客户端；请在普通（非受限）终端里重跑本命令。");
                blockedByEnvironment.Add(name);
            }
            catch (Exception ex)
            {
                // 打出完整堆栈：用例失败时"哪一行"比"什么错"更值钱。
                Console.WriteLine($"  [失败] 用例抛异常：{ex.GetType().Name} {ex.Message}");
                Console.WriteLine("        " + ex.StackTrace?.Replace("\n", "\n        "));
                failures++;
                failedCases.Add(name);
            }
        }

        Console.WriteLine();
        if (failures == 0 && blockedByEnvironment.Count == 0)
        {
            Console.WriteLine($"IPC: PASS（{cases.Length} 个用例）");
            return 0;
        }

        if (failures == 0 && blockedByEnvironment.Count > 0)
        {
            Console.WriteLine($"IPC: 结论无效（{blockedByEnvironment.Count}/{cases.Length} 个用例被运行环境挡住，其余通过）");
            Console.WriteLine("     被挡住的用例：" + string.Join(", ", blockedByEnvironment));
            Console.WriteLine("     原因：当前进程上下文不允许连接命名管道（沙箱/受限令牌）。请在普通终端里重跑：");
            Console.WriteLine("       powershell -File tools\\verify-ipc.ps1");
            return 3;
        }

        Console.WriteLine($"IPC: FAIL（{failures}/{cases.Length} 个用例失败）");
        if (failedCases.Count > 0) Console.WriteLine("     失败用例：" + string.Join(", ", failedCases));
        if (blockedByEnvironment.Count > 0) Console.WriteLine("     另被环境挡住：" + string.Join(", ", blockedByEnvironment));
        return 1;
    }

    // ---------------- 用例 ----------------

    private static bool Handshake(string configDirectory, string profile, int timeoutSeconds)
    {
        using var client = Connect(configDirectory, profile, timeoutSeconds);

        // 未握手先发别的消息：必须被拒，而连接不能断（否则界面会把协议笔误当成"引擎挂了"）。
        client.Send(new PingMessage("before-hello"));
        ErrorMessage? error = client.Receive<ErrorMessage>();
        bool rejected = Check(error?.Code == IpcErrorCodes.NotHandshaken, $"未握手先发 Ping 应回 ENotHandshaken（实际 {error?.Code}）");

        client.Send(new HelloMessage(IpcProtocol.Version, "Kmt.Stability.Harness/ipc"));
        HelloAckMessage? ack = client.Receive<HelloAckMessage>();
        bool ok = Check(ack is not null, "握手应收到 HelloAck");
        ok &= Check(ack?.ReadOnly == false, "协议版本一致时不应降级为只读");
        ok &= Check(ack?.Profile == profile, $"HelloAck.profile 应为 {profile}（实际 {ack?.Profile}）");
        ok &= Check(ack?.ProtocolVersion == IpcProtocol.Version, "HelloAck.protocolVersion 应为引擎协议版本");

        client.Send(new PingMessage("after-hello"));
        PongMessage? pong = client.Receive<PongMessage>();
        ok &= Check(pong?.Nonce == "after-hello", "Pong 应原样回传 nonce");
        ok &= Check(pong?.UptimeMs >= 0, "Pong.uptimeMs 应可读");

        return rejected && ok;
    }

    private static bool VersionMismatch(string configDirectory, string profile, int timeoutSeconds)
    {
        using var client = Connect(configDirectory, profile, timeoutSeconds);

        client.Send(new HelloMessage(IpcProtocol.Version + 998, "Kmt.Stability.Harness/ipc"));
        HelloAckMessage? ack = client.Receive<HelloAckMessage>();
        bool ok = Check(ack?.ReadOnly == true, "版本不匹配必须降级为只读");
        ok &= Check(!string.IsNullOrWhiteSpace(ack?.Warning), "降级时必须给出原因");

        // 只读连接不允许写路径。
        client.Send(new ReloadFromDiskMessage());
        ErrorMessage? blocked = client.Receive<ErrorMessage>();
        ok &= Check(blocked?.Code == IpcErrorCodes.ProtocolVersionMismatch,
            $"只读连接上 ReloadFromDisk 应回 EProtocolVersionMismatch（实际 {blocked?.Code}）");

        // 只读消息仍然可用 —— 这正是不掐断连接的意义。
        client.Send(new GetStateMessage());
        StateMessage? state = client.Receive<StateMessage>();
        ok &= Check(state is not null, "只读连接仍应允许 GetState");

        client.Send(new PingMessage("readonly-ping"));
        ok &= Check(client.Receive<PongMessage>()?.Nonce == "readonly-ping", "只读连接仍应允许 Ping");

        return ok;
    }

    private static bool GetState(string configDirectory, string profile, int timeoutSeconds)
    {
        StatusSnapshot? status = StatusSnapshot.TryLoad(StatusFilePath(configDirectory, profile));

        using var client = Connect(configDirectory, profile, timeoutSeconds);
        client.Handshake(profile);
        client.Send(new GetStateMessage());
        StateMessage? state = client.Receive<StateMessage>();
        if (!Check(state is not null, "GetState 应收到 State")) return false;

        bool ok = Check(state!.Macros.ValueKind == JsonValueKind.Object, "State.macros 应是完整配置文档对象");
        ok &= Check(state.Macros.TryGetProperty("version", out JsonElement version) && version.GetInt32() == PresetDocument.CurrentVersion,
            $"State.macros.version 应为 {PresetDocument.CurrentVersion}（v3 两层结构）");
        ok &= Check(state.Macros.TryGetProperty("presets", out JsonElement presets) && presets.ValueKind == JsonValueKind.Array,
            "State.macros.presets 应是数组（v3 结构：预设 → 应用套 → 宏）");

        // 与状态文件同源：两边不一致就说明有两套计数口径（这正是要避免的事）。
        if (status is not null)
        {
            ok &= Check(state.Counters.TriggersFired == status.TriggersFired,
                $"State.counters.triggersFired 应与 status.json 一致（{state.Counters.TriggersFired} vs {status.TriggersFired}）");
            ok &= Check(state.HookInstalled == status.HookInstalled,
                $"State.hookInstalled 应与 status.json 一致（{state.HookInstalled} vs {status.HookInstalled}）");
        }

        int macroCount = CountMacros(state.Macros);
        ok &= Check(macroCount >= 0, $"State.macros 里的宏应当是数组可数（实际 {macroCount}）");

        return ok;
    }

    private static bool Reload(string configDirectory, string profile, int timeoutSeconds)
    {
        string configPath = Path.Combine(configDirectory, "engine.json");
        string original = File.ReadAllText(configPath);

        try
        {
            using var client = Connect(configDirectory, profile, timeoutSeconds);
            client.Handshake(profile);

            client.Send(new GetStateMessage());
            StateMessage? before = client.Receive<StateMessage>();
            if (!Check(before is not null, "重载前应能读到 State")) return false;

            int macrosBefore = CountMacros(before!.Macros);

            // 加一条宏再让引擎重载：修订号必须递增、宏数必须 +1。
            File.WriteAllText(configPath, AddOneMacro(original), new UTF8Encoding(false));

            client.Send(new ReloadFromDiskMessage());
            ReloadResultMessage? result = client.Receive<ReloadResultMessage>();
            bool ok = Check(result is not null, "ReloadFromDisk 应收到 ReloadResult");
            ok &= Check(result?.Healthy == true, $"重载应成功（error={result?.Error}）");
            ok &= Check(result?.MacroCount == macrosBefore + 1, $"重载后宏数应为 {macrosBefore + 1}（实际 {result?.MacroCount}）");

            client.Send(new GetStateMessage());
            StateMessage? after = client.Receive<StateMessage>();
            ok &= Check(after is not null && after.Revision > before.Revision,
                $"重载后修订号必须递增（{before.Revision} -> {after?.Revision}）");
            ok &= Check(after is not null && CountMacros(after.Macros) == macrosBefore + 1, "GetState 也应反映新增的宏");

            return ok;
        }
        finally
        {
            File.WriteAllText(configPath, original, new UTF8Encoding(false));
        }
    }

    /// <summary>
    /// v3 文档里的宏数：只数**当前顶层预设**下的宏 —— 引擎的「宏总数/可用」就是这个口径
    /// （应用套之间是互斥选择，不是叠加）。
    /// </summary>
    private static int CountMacros(JsonElement document)
    {
        if (!document.TryGetProperty("presets", out JsonElement presets) ||
            presets.ValueKind != JsonValueKind.Array || presets.GetArrayLength() == 0)
        {
            return -1;
        }

        JsonElement preset = presets[0];
        if (document.TryGetProperty("settings", out JsonElement settings) &&
            settings.TryGetProperty("activePresetId", out JsonElement activeId) &&
            activeId.ValueKind == JsonValueKind.String)
        {
            string? wanted = activeId.GetString();
            foreach (JsonElement candidate in presets.EnumerateArray())
            {
                if (candidate.TryGetProperty("id", out JsonElement candidateId) &&
                    string.Equals(candidateId.GetString(), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    preset = candidate;
                    break;
                }
            }
        }

        int count = 0;
        if (preset.TryGetProperty("apps", out JsonElement apps) && apps.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement app in apps.EnumerateArray())
            {
                if (app.TryGetProperty("macros", out JsonElement macros) && macros.ValueKind == JsonValueKind.Array)
                {
                    count += macros.GetArrayLength();
                }
            }
        }

        return count;
    }

    /// <summary>
    /// 往当前顶层预设的**第一个应用套**里追加一条宏，其余内容原样保留（不碰用户配置的其它部分）。
    /// 用 JsonNode 而不是手写 JSON：v3 是三层嵌套，手写很容易把结构写歪。
    /// </summary>
    private static string AddOneMacro(string json)
    {
        var root = JsonNode.Parse(json)?.AsObject() ?? throw new InvalidOperationException("配置不是 JSON 对象");
        var presets = root["presets"]?.AsArray() ?? throw new InvalidOperationException("配置里没有 presets");

        string? activeId = root["settings"]?["activePresetId"]?.GetValue<string>();
        JsonNode preset = presets.FirstOrDefault(p =>
            string.Equals(p?["id"]?.GetValue<string>(), activeId, StringComparison.OrdinalIgnoreCase)) ?? presets[0]!;

        var apps = preset["apps"]?.AsArray() ?? throw new InvalidOperationException("预设里没有 apps");
        if (apps.Count == 0) throw new InvalidOperationException("预设里没有应用套");

        var app = apps[0]!.AsObject();
        if (app["macros"] is not JsonArray macros)
        {
            macros = new JsonArray();
            app["macros"] = macros;
        }

        macros.Add(new JsonObject
        {
            ["id"] = "ipc-added",
            ["name"] = "ipc-added",
            ["enabled"] = true,
            ["trigger"] = new JsonObject
            {
                ["mode"] = "all",
                ["hotkey"] = "ctrl+alt+f12",
            },
            ["action"] = new JsonObject
            {
                ["id"] = "text",
            },
        });

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static bool Subscribe(string configDirectory, string profile, int timeoutSeconds)
    {
        using var client = Connect(configDirectory, profile, timeoutSeconds);
        client.Handshake(profile);

        client.Send(new SubscribeMessage());
        SubscribedMessage? subscribed = client.Receive<SubscribedMessage>();
        if (!Check(subscribed is not null, "Subscribe 应收到 Subscribed")) return false;

        // 制造一个事件：重载会发布 config_reloaded。用它验证"序号连续 + 事件确实推到了订阅者"。
        client.Send(new ReloadFromDiskMessage());
        ReloadResultMessage? result = client.Receive<ReloadResultMessage>();
        if (!Check(result is not null, "重载应返回 ReloadResult")) return false;

        EventMessage? first = client.Receive<EventMessage>();
        bool ok = Check(first is not null, "订阅者应收到事件");
        ok &= Check(first?.Seq == subscribed!.NextSeq, $"首个事件序号应为 {subscribed?.NextSeq}（实际 {first?.Seq}）");
        ok &= Check(first?.Kind == IpcEventKinds.ConfigReloaded, $"事件类型应为 config_reloaded（实际 {first?.Kind}）");
        ok &= Check(first?.Payload.ValueKind == JsonValueKind.Object, "事件应有 payload");

        // 再来一次：序号必须严格递增（客户端据此判断有没有漏收）。
        client.Send(new ReloadFromDiskMessage());
        client.Receive<ReloadResultMessage>();
        EventMessage? second = client.Receive<EventMessage>();
        ok &= Check(second is not null && second.Seq == first!.Seq + 1, "后续事件序号必须严格递增");

        return ok;
    }

    /// <summary>
    /// M2b 写路径的端到端验收（判据见 docs/M2-IPC.md 5.8/5.9 与 M2B-ACCEPTANCE）。
    ///
    /// 这一组用例的重点不是"能写进去"，而是**失败时磁盘有没有被动过**：
    /// 整档替换把并发编辑的冲突简化成一次 revision 比较，但前提是"拒绝"必须是真的拒绝。
    /// </summary>
    private static bool Write(string configDirectory, string profile, int timeoutSeconds)
    {
        string configPath = Path.Combine(configDirectory, "engine.json");

        using var client = Connect(configDirectory, profile, timeoutSeconds);
        client.Handshake(profile);
        client.Send(new SubscribeMessage());
        SubscribedMessage? subscribed = client.Receive<SubscribedMessage>();
        if (!Check(subscribed is not null, "Subscribe 应收到 Subscribed")) return false;

        client.Send(new GetStateMessage());
        StateMessage? state = client.Receive<StateMessage>();
        if (!Check(state is not null, "GetState 应收到 State")) return false;

        long revision = state!.Revision;
        int macrosBefore = CountMacros(state.Macros);
        string diskBefore = File.ReadAllText(configPath);

        // 1) 正常写入：提交"多一条宏"的整档文档。
        var apply = new ApplyChangesMessage(revision, AddOneMacroToDocument(state.Macros), "ipc 验收");
        client.Send(apply);
        ChangeAppliedMessage? applied = client.Receive<ChangeAppliedMessage>();
        bool ok = Check(applied is not null, "ApplyChanges 应收到 ChangeApplied");
        ok &= Check(applied?.Applied == true, $"写入应成功（error={applied?.Error}）");
        ok &= Check(applied?.Revision == revision + 1, $"写入后修订号应为 {revision + 1}（实际 {applied?.Revision}）");
        ok &= Check(applied?.Changes.Count > 0, "写入应答里应带改动清单（审计与界面提示都靠它）");
        ok &= Check(applied?.Changes.Any(c => c.Scope == "macro" && c.Kind == "added") == true,
            $"改动清单里应有「新增宏」（实际：{string.Join(" | ", applied?.Changes.Select(c => $"{c.Kind} {c.Path}") ?? Array.Empty<string>())}）");

        // 2) 落盘必须真的发生（引擎是唯一真源：内存改了而磁盘没改，下一次启动就丢）。
        string diskAfter = File.ReadAllText(configPath);
        ok &= Check(diskAfter != diskBefore, "engine.json 必须被改动");
        ok &= Check(diskAfter.Contains("ipc-added", StringComparison.Ordinal), "新宏必须出现在 engine.json 里");

        // 3) 事件：写入成功要广播 config_applied（界面据此刷新，不必轮询）。
        //    注意：事件与应答在同一条流上，谁先到不保证（实测事件先到），所以从收集到的事件里找，
        //    而不是要求"下一条消息就是事件"。
        EventMessage? appliedEvent = client.FindEvent(IpcEventKinds.ConfigApplied);
        ok &= Check(appliedEvent is not null,
            $"写入后应收到 config_applied 事件（实际收到：{string.Join(", ", client.Events.Select(e => e.Kind))}）");
        ok &= Check(appliedEvent?.Seq == subscribed!.NextSeq,
            $"首个事件序号应为 {subscribed?.NextSeq}（实际 {appliedEvent?.Seq}）");
        long appliedEventRevision = appliedEvent is null ? -1 : ReadRevision(appliedEvent);
        ok &= Check(appliedEvent is not null && appliedEventRevision == applied!.Revision,
            $"事件里的修订号应与应答一致（事件 {appliedEventRevision}，应答 {applied?.Revision}）");

        // 4) 过期 revision：必须拒绝，且磁盘一个字节都不能动。
        string diskBeforeStale = File.ReadAllText(configPath);
        client.Send(new ApplyChangesMessage(revision, AddOneMacroToDocument(state.Macros), "过期写入"));
        ChangeAppliedMessage? stale = client.Receive<ChangeAppliedMessage>();
        ok &= Check(stale?.Applied == false, "过期 revision 的写入必须被拒绝");
        ok &= Check(stale?.Error?.StartsWith(IpcErrorCodes.StaleRevision, StringComparison.Ordinal) == true,
            $"过期 revision 应回 {IpcErrorCodes.StaleRevision}（实际 {stale?.Error}）");
        ok &= Check(stale?.Revision == revision + 1, $"被拒绝时修订号不应变化（实际 {stale?.Revision}）");
        ok &= Check(File.ReadAllText(configPath) == diskBeforeStale, "被拒绝的写入不得改动 engine.json");

        // 5) 版本号过新：同样拒绝（"版本号是唯一的拒绝依据"，写路径也要守这条）。
        client.Send(new ApplyChangesMessage(revision + 1, TooNewDocument(), "过新版本"));
        ChangeAppliedMessage? tooNew = client.Receive<ChangeAppliedMessage>();
        ok &= Check(tooNew?.Applied == false, "版本号过新的文档必须被拒绝");
        ok &= Check(tooNew?.Error?.StartsWith(IpcErrorCodes.InvalidConfig, StringComparison.Ordinal) == true,
            $"过新版本应回 {IpcErrorCodes.InvalidConfig}（实际 {tooNew?.Error}）");
        ok &= Check(File.ReadAllText(configPath) == diskBeforeStale, "被拒绝的过新文档不得改动 engine.json");

        // 6) 连接必须仍然可用（拒绝不是断连）。
        client.Send(new GetStateMessage());
        StateMessage? after = client.Receive<StateMessage>();
        ok &= Check(after?.Revision == revision + 1, "被拒绝之后连接仍应可用且状态一致");

        // 7) 运行期切换：切一个不存在的顶层 → ENotFound；切存在的 → applied。
        client.Send(new SelectPresetMessage("no-such-preset"));
        SwitchResultMessage? notFound = client.Receive<SwitchResultMessage>();
        ok &= Check(notFound?.Applied == false && notFound.Error?.StartsWith(IpcErrorCodes.NotFound, StringComparison.Ordinal) == true,
            $"不存在的顶层应回 {IpcErrorCodes.NotFound}（实际 {notFound?.Error}）");

        string? presetId = FirstPresetId(after!.Macros);
        if (presetId is not null)
        {
            client.Send(new SelectPresetMessage(presetId));
            SwitchResultMessage? switched = client.Receive<SwitchResultMessage>();
            ok &= Check(switched?.Applied == true, $"切换顶层应成功（error={switched?.Error}）");
            ok &= Check(string.Equals(switched?.ActivePresetId, presetId, StringComparison.OrdinalIgnoreCase),
                $"SwitchResult 应回报当前顶层 {presetId}（实际 {switched?.ActivePresetId}）");
            ok &= Check(switched?.AppSetLocked == false, "切换顶层应解除应用套手动锁定");
        }

        // 8) 手动选择应用套 → 锁定；恢复自动 → 解锁。两者都只改运行期状态，不写盘。
        string diskBeforeSwitch = File.ReadAllText(configPath);
        string? appSetId = FirstAppSetId(after.Macros);
        if (appSetId is not null)
        {
            client.Send(new SelectAppSetMessage(appSetId));
            SwitchResultMessage? locked = client.Receive<SwitchResultMessage>();
            ok &= Check(locked?.Applied == true && locked.AppSetLocked,
                $"手动选择应用套应成功并进入锁定状态（applied={locked?.Applied}, locked={locked?.AppSetLocked}, error={locked?.Error}）");
            ok &= Check(string.Equals(locked?.ActiveAppSetId, appSetId, StringComparison.OrdinalIgnoreCase),
                $"锁定后当前应用套应为 {appSetId}（实际 {locked?.ActiveAppSetId}）");

            client.Send(new SelectAppSetMessage(null));
            SwitchResultMessage? released = client.Receive<SwitchResultMessage>();
            ok &= Check(released?.Applied == true && !released.AppSetLocked,
                $"恢复自动应成功并解除锁定（applied={released?.Applied}, locked={released?.AppSetLocked}, error={released?.Error}）");
        }

        ok &= Check(File.ReadAllText(configPath) == diskBeforeSwitch, "应用套切换是运行期状态，不应写盘");

        return ok;
    }

    /// <summary>提交一份"版本号比引擎新"的文档：写路径必须拒绝，绝不按"没有宏"处理。</summary>
    private static JsonElement TooNewDocument() => JsonSerializer.SerializeToElement(new
    {
        version = PresetDocument.CurrentVersion + 1,
        presets = Array.Empty<object>(),
        settings = new { },
    });

    private static JsonElement AddOneMacroToDocument(JsonElement document)
    {
        JsonNode root = JsonNode.Parse(document.GetRawText())!.AsObject();
        var presets = root["presets"]?.AsArray() ?? throw new InvalidOperationException("文档里没有 presets");

        string? activeId = root["settings"]?["activePresetId"]?.GetValue<string>();
        JsonNode preset = presets.FirstOrDefault(p =>
            string.Equals(p?["id"]?.GetValue<string>(), activeId, StringComparison.OrdinalIgnoreCase)) ?? presets[0]!;

        var apps = preset["apps"]?.AsArray() ?? throw new InvalidOperationException("预设里没有 apps");
        if (apps.Count == 0) throw new InvalidOperationException("预设里没有应用套");

        var app = apps[0]!.AsObject();
        if (app["macros"] is not JsonArray macros)
        {
            macros = new JsonArray();
            app["macros"] = macros;
        }

        macros.Add(new JsonObject
        {
            ["id"] = "ipc-added",
            ["name"] = "ipc-added",
            ["enabled"] = true,
            ["trigger"] = new JsonObject { ["mode"] = "all", ["hotkey"] = "ctrl+alt+f12" },
            ["action"] = new JsonObject { ["id"] = "text" },
        });

        return JsonSerializer.SerializeToElement(root);
    }

    private static string? FirstPresetId(JsonElement document) =>
        document.TryGetProperty("presets", out JsonElement presets) &&
        presets.ValueKind == JsonValueKind.Array && presets.GetArrayLength() > 0
            ? presets[0].GetProperty("id").GetString()
            : null;

    /// <summary>事件负载里的修订号（读不到返回 0）。</summary>
    private static long ReadRevision(EventMessage evt) =>
        evt.Payload.ValueKind == JsonValueKind.Object &&
        evt.Payload.TryGetProperty("revision", out JsonElement revision) &&
        revision.TryGetInt64(out long value)
            ? value
            : 0;

    private static string? FirstAppSetId(JsonElement document)
    {
        if (FirstPresetId(document) is not null &&
            document.GetProperty("presets")[0].TryGetProperty("apps", out JsonElement apps) &&
            apps.ValueKind == JsonValueKind.Array && apps.GetArrayLength() > 0)
        {
            return apps[0].GetProperty("id").GetString();
        }

        return null;
    }

    private static bool BadFrame(string configDirectory, string profile, int timeoutSeconds)
    {
        using var client = Connect(configDirectory, profile, timeoutSeconds);
        client.Handshake(profile);

        // 1) 超长行：必须在读取阶段就被判为坏帧（不是先读进内存再判断）。
        client.SendRaw(new string('x', IpcProtocol.MaxLineBytes + 64));
        ErrorMessage? tooLong = client.Receive<ErrorMessage>();
        bool ok = Check(tooLong?.Code == IpcErrorCodes.BadFrame, $"超长行应回 EBadFrame（实际 {tooLong?.Code}）");

        // 2) 非法 JSON。
        client.SendRaw("{ this is not json ");
        ErrorMessage? bad = client.Receive<ErrorMessage>();
        ok &= Check(bad?.Code == IpcErrorCodes.BadFrame, $"非法 JSON 应回 EBadFrame（实际 {bad?.Code}）");

        // 3) 未知消息类型。
        client.SendRaw("{\"type\":\"NoSuchMessage\"}");
        ErrorMessage? unknown = client.Receive<ErrorMessage>();
        ok &= Check(unknown?.Code == IpcErrorCodes.UnknownMessage, $"未知类型应回 EUnknownMessage（实际 {unknown?.Code}）");

        // 4) 连接必须还活着 —— 这是"错误不断连"的核心判据。
        client.Send(new PingMessage("still-alive"));
        ok &= Check(client.Receive<PongMessage>()?.Nonce == "still-alive", "坏帧之后连接必须仍然可用");

        return ok;
    }

    private static bool Acl(string configDirectory, string profile)
    {
        // 从引擎日志里读它自己启动时记录的 DACL：这是对**在跑的那个管道**的断言，
        // 而不是"我相信代码里设过"。
        string logDirectory = Path.Combine(configDirectory, "logs");
        if (!Directory.Exists(logDirectory))
        {
            Console.WriteLine($"  [失败] 日志目录不存在：{logDirectory}（引擎没起来？）");
            return false;
        }

        string? line = Directory.GetFiles(logDirectory, "engine-*.log")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .SelectMany(ReadSharedLines)
            .LastOrDefault(text => text.Contains("IPC_LISTEN", StringComparison.Ordinal));

        if (line is null)
        {
            Console.WriteLine("  [失败] 日志里没有 IPC_LISTEN 行（引擎未启动 IPC 管道？）");
            return false;
        }

        Console.WriteLine("  " + line.Trim());
        int start = line.IndexOf("ACL：", StringComparison.Ordinal);
        int end = line.IndexOf('；', start + 4);
        if (start < 0 || end < 0)
        {
            Console.WriteLine("  [失败] IPC_LISTEN 行里读不到 ACL 列表");
            return false;
        }

        var identities = line[(start + 4)..end]
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var expected = new[] { "SYSTEM", "当前用户" }.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        bool ok = Check(identities.Length == expected.Length, $"ACL 应恰好有 2 项（实际 {identities.Length}：{string.Join(", ", identities)}）");
        ok &= Check(identities.SequenceEqual(expected), $"ACL 只能是 SYSTEM + 当前用户（实际 {string.Join(", ", identities)}）");
        return ok;
    }

    private static bool NoHook(string configDirectory, string profile)
    {
        StatusSnapshot? status = StatusSnapshot.TryLoad(StatusFilePath(configDirectory, profile));
        if (!Check(status is not null, "应能读到状态文件")) return false;

        bool ok = Check(status!.NoHook, "状态里 noHook 应为 true");
        ok &= Check(!status.HookInstalled, "状态里 hookInstalled 应为 false");
        ok &= Check(status.HookInstalls == 0, $"--no-hook 实例的 hookInstalls 必须恒为 0（实际 {status.HookInstalls}）");
        ok &= Check(status.HookReinstalls == 0, $"--no-hook 实例的 hookReinstalls 必须恒为 0（实际 {status.HookReinstalls}）");

        string report = status.ToReport();
        ok &= Check(report.Contains("无钩子"), "报告里应标注『无钩子（IPC 测试）』");

        return ok;
    }

    private static bool Shutdown(string configDirectory, string profile, int timeoutSeconds)
    {
        StatusSnapshot? status = StatusSnapshot.TryLoad(StatusFilePath(configDirectory, profile));
        int processId = status?.ProcessId ?? 0;

        using (var client = Connect(configDirectory, profile, timeoutSeconds))
        {
            client.Handshake(profile);

            client.Send(new SubscribeMessage());
            client.Receive<SubscribedMessage>();

            client.Send(new ShutdownMessage("IPC 用例：验证停止路径"));
            ShutdownAckMessage? ack = client.Receive<ShutdownAckMessage>();
            bool ok = Check(ack?.Accepted == true, "Shutdown 应被接受");

            // 订阅者与未订阅的客户端都应收到 EngineStopping：它区分"引擎主动停"与"管道坏了"。
            EventMessage? stoppingEvent = client.Receive<EventMessage>();
            ok &= Check(stoppingEvent?.Kind == IpcEventKinds.EngineStopping,
                $"订阅者应收到 engine_stopping 事件（实际 {stoppingEvent?.Kind}）");
            ok &= Check(client.ReceiveRaw().Contains("EngineStopping", StringComparison.Ordinal),
                "也应收到独立的 EngineStopping 消息");

            // 进程应当真的退出（托盘/无托盘两种模式都走同一条落账路径）。
            bool exited = WaitForExit(processId, TimeSpan.FromSeconds(timeoutSeconds));
            ok &= Check(exited, $"引擎进程 {processId} 应在超时内退出");

            // 会话标记必须被清掉、累计记录必须写了一条 —— 否则"引擎主动停"和"被强杀"就区分不了。
            ok &= Check(!File.Exists(SessionMarkerPath(configDirectory, profile)),
                "会话标记应被清除（说明是正常收尾，不是被强杀）");

            string historyPath = Path.Combine(configDirectory, SessionHistoryStore.FileName);
            ok &= Check(File.Exists(historyPath), "应写入了累计挂机会话记录");
            if (File.Exists(historyPath))
            {
                string last = File.ReadLines(historyPath).LastOrDefault(l => l.Trim().Length > 0) ?? "";
                Console.WriteLine("  " + last);
                ok &= Check(last.Contains("IPC 用例", StringComparison.Ordinal), "最后一条会话记录应标明是 IPC 请求停止");
            }

            return ok;
        }
    }

    private static bool Protocol(string configDirectory, string profile, int timeoutSeconds)
    {
        // 进程内协议验收：把同一套 IpcConnection 跑在**匿名管道**上（命名管道在这个受限上下文里
        // 连客户端都建不起来）。它验证的是协议/分派本身：握手、只读降级、错误不断连、事件序号、停止应答。
        // 传输层（真命名管道 + 真引擎接线）由 tools/verify-ipc.ps1 在普通终端里跑。
        string logDirectory = Path.Combine(configDirectory, "logs");
        Directory.CreateDirectory(logDirectory);
        using var log = new EngineLog(logDirectory, "ipc-inproc", retainDays: 1, mirrorToConsole: false);

        var bus = new IpcEventBus();
        var options = new IpcServerOptions { PipeName = "inproc", MaxConnections = 8 };
        var stats = new IpcServerStats();
        var engine = new StubEngine();

        bool ok = true;

        // ---- 1) 未握手先发别的消息：必须被拒，且连接保留 ----
        ok &= WithConnection(log, bus, options, stats, engine, TimeSpan.FromSeconds(timeoutSeconds), () =>
        {
            using var client = InProcessClient(timeoutSeconds);
            client.Send(new PingMessage("before-hello"));
            ErrorMessage? rejected = client.Receive<ErrorMessage>();
            bool local = Check(rejected?.Code == IpcErrorCodes.NotHandshaken,
                $"未握手先发 Ping 应回 ENotHandshaken（实际 {rejected?.Code}）");

            // 连接必须还活着：立刻补握手应当成功。
            client.Send(new HelloMessage(IpcProtocol.Version, "inproc"));
            HelloAckMessage? ack = client.Receive<HelloAckMessage>();
            local &= Check(ack is not null && !ack.ReadOnly, "被拒之后仍应能完成握手（错误不断连）");
            local &= Check(ack?.Profile == "inproc", $"HelloAck.profile 应为 inproc（实际 {ack?.Profile}）");
            local &= Check(ack?.NoHook == true, "HelloAck.noHook 应反映 --no-hook");

            client.Send(new PingMessage("n-1"));
            local &= Check(client.Receive<PongMessage>()?.Nonce == "n-1", "Pong 应原样回传 nonce");

            client.Send(new GetStateMessage());
            StateMessage? state = client.Receive<StateMessage>();
            local &= Check(state is not null && state!.Macros.ValueKind == JsonValueKind.Object, "GetState 应返回宏文档对象");
            local &= Check(state?.HookInstalled == false, "无钩子实例的 State.hookInstalled 应为 false");

            return local;
        });

        // ---- 2) M2b 写路径与运行期切换：分派必须真的落到引擎上 ----
        // 这一节跑在匿名管道上，所以连受限上下文也能执行；真命名管道的端到端由 "write" 用例覆盖。
        engine.Bus = bus;   // 让桩在写入时也广播事件（复现"事件插在应答前面"）
        ok &= WithConnection(log, bus, options, stats, engine, TimeSpan.FromSeconds(timeoutSeconds), () =>
        {
            using var client = InProcessClient(timeoutSeconds);
            client.Handshake("inproc");
            client.Send(new SubscribeMessage());
            client.Receive<SubscribedMessage>();

            long revisionBefore = engine.Revision;

            client.Send(new ApplyChangesMessage(revisionBefore, JsonSerializer.SerializeToElement(new
            {
                version = PresetDocument.CurrentVersion,
                presets = Array.Empty<object>(),
                settings = new { },
            }), "inproc 写入"));

            // 关键：应答前面还插着一条 config_applied 事件，Receive<T> 必须照样拿到应答。
            ChangeAppliedMessage? applied = client.Receive<ChangeAppliedMessage>();
            bool local = Check(applied is not null,
                $"ApplyChanges 应收到 ChangeApplied（事件与应答交错时也不能错位；" +
                $"实际收到的事件：{string.Join(", ", client.Events.Select(e => e.Kind))}）");
            local &= Check(applied?.Applied == true, $"写入应成功（error={applied?.Error}）");
            local &= Check(engine.Revision == revisionBefore + 1, "写入成功后引擎修订号应 +1");
            local &= Check(client.FindEvent(IpcEventKinds.ConfigApplied) is not null,
                "先到的那条 config_applied 事件应被收集下来（而不是被丢掉）");

            // 过期 revision：桩引擎同样必须拒绝（这条语义属于协议，而不是某个实现的细节）。
            client.Send(new ApplyChangesMessage(revisionBefore, JsonSerializer.SerializeToElement(new
            {
                version = PresetDocument.CurrentVersion,
                presets = Array.Empty<object>(),
                settings = new { },
            }), "inproc 过期写入"));

            ChangeAppliedMessage? stale = client.Receive<ChangeAppliedMessage>();
            local &= Check(stale?.Applied == false &&
                           stale.Error?.StartsWith(IpcErrorCodes.StaleRevision, StringComparison.Ordinal) == true,
                $"过期 revision 应回 {IpcErrorCodes.StaleRevision}（实际 {stale?.Error}）");
            local &= Check(engine.Revision == revisionBefore + 1, "被拒绝的写入不应改变修订号");

            client.Send(new SelectPresetMessage("preset-x"));
            SwitchResultMessage? preset = client.Receive<SwitchResultMessage>();
            local &= Check(preset?.Applied == true, $"SelectPreset 应成功（error={preset?.Error}）");
            local &= Check(preset?.ActivePresetId == "preset-x", $"SwitchResult 应回报 preset-x（实际 {preset?.ActivePresetId}）");

            client.Send(new SelectAppSetMessage("appset-x"));
            SwitchResultMessage? locked = client.Receive<SwitchResultMessage>();
            local &= Check(locked?.Applied == true && locked.AppSetLocked, "SelectAppSet 应成功并锁定");

            client.Send(new SelectAppSetMessage(null));
            SwitchResultMessage? released = client.Receive<SwitchResultMessage>();
            local &= Check(released?.Applied == true && !released.AppSetLocked, "SelectAppSet(null) 应恢复自动");

            return local;
        });

        // ---- 2b) M3a 动作目录与试运行：分派必须真的落到引擎 ----
        ok &= WithConnection(log, bus, options, stats, engine, TimeSpan.FromSeconds(timeoutSeconds), () =>
        {
            using var client = InProcessClient(timeoutSeconds);
            client.Handshake("inproc");

            client.Send(new GetActionsMessage());
            ActionsMessage? catalog = client.Receive<ActionsMessage>();
            bool local = Check(catalog is not null, "GetActions 应收到 Actions");
            local &= Check(catalog?.ActionContractVersion == Kmt.Contracts.Actions.ActionContract.Version,
                $"目录应带上动作契约版本（实际 {catalog?.ActionContractVersion}）");
            local &= Check(catalog?.Actions.Count == 1, $"目录里应有 1 个动作（实际 {catalog?.Actions.Count}）");
            local &= Check(catalog?.Plugins.Count == 1, "目录里应带每个插件的加载结果（成功与失败都如实带出）");
            local &= Check(catalog?.Plugins[0].Sha256.Length > 0, "插件条目应带 SHA256（排查「跑的是哪一份」）");

            var parameters = new ActionParameters();
            parameters.Set("text", "hi");
            client.Send(new TryRunActionMessage("stub_action", parameters, "m1"));
            TryRunResultMessage? ran = client.Receive<TryRunResultMessage>();
            local &= Check(ran?.Ok == true, $"试运行应成功（error={ran?.Error}）");
            local &= Check(engine.TryRunCount == 1, "引擎确实执行了一次（不是界面自己演的）");

            client.Send(new TryRunActionMessage("no.such.action", new ActionParameters(), null));
            TryRunResultMessage? unknown = client.Receive<TryRunResultMessage>();
            local &= Check(unknown?.Error == IpcErrorCodes.UnknownAction,
                $"目录里没有的动作应回 EUnknownAction（实际 {unknown?.Error}）");

            return local;
        });

        // ---- 2b-2) M3b 全局「启用宏」开关：只改运行期状态，分派必须真的落到引擎 ----
        ok &= WithConnection(log, bus, options, stats, engine, TimeSpan.FromSeconds(timeoutSeconds), () =>
        {
            using var client = InProcessClient(timeoutSeconds);
            client.Handshake("inproc");

            client.Send(new SetMacrosActiveMessage(false, "验收：关掉开关"));
            MacrosActiveResultMessage? off = client.Receive<MacrosActiveResultMessage>();
            bool local = Check(off is { Applied: true, MacrosActive: false },
                $"关掉开关应成功（实际 applied={off?.Applied}，active={off?.MacrosActive}）");
            local &= Check(!engine.MacrosActive, "引擎确实关了开关（不是界面自己演的）");

            // 状态里必须能读到开关：界面就靠这一份对齐勾选框。
            client.Send(new GetStateMessage());
            StateMessage? state = client.Receive<StateMessage>();
            local &= Check(state is { MacrosActive: false },
                $"GetState 必须带回全局开关状态（实际 {state?.MacrosActive}）");

            client.Send(new SetMacrosActiveMessage(true, "验收：打开开关"));
            MacrosActiveResultMessage? on = client.Receive<MacrosActiveResultMessage>();
            local &= Check(on is { Applied: true, MacrosActive: true } && engine.MacrosActive,
                "再打开开关应当成功，且引擎状态回到启用");

            return local;
        });

        // ---- 2c) 热键录制：分派必须真的落到引擎（真实录制只能由引擎的钩子做） ----
        ok &= WithConnection(log, bus, options, stats, engine, TimeSpan.FromSeconds(timeoutSeconds), () =>
        {
            using var client = InProcessClient(timeoutSeconds);
            client.Handshake("inproc");

            client.Send(new BeginHotkeyRecordingMessage { TotalTimeoutMs = 45_000 });
            HotkeyRecordingMessage? started = client.Receive<HotkeyRecordingMessage>();
            bool local = Check(started?.Active == true, $"BeginHotkeyRecording 应回「正在录制」（error={started?.Error}）");
            local &= Check(started?.TotalTimeoutMs == 45_000, "应答应带回本段录制的上限（界面据此显示倒计时）");
            local &= Check(engine.RecordingActive, "引擎确实进入了录制态（不是界面自己演的）");

            client.Send(new CancelHotkeyRecordingMessage());
            HotkeyRecordingMessage? stopped = client.Receive<HotkeyRecordingMessage>();
            local &= Check(stopped?.Active == false, "CancelHotkeyRecording 应回「已停止」");
            local &= Check(!engine.RecordingActive, "引擎确实退出了录制态");

            return local;
        });

        // ---- 3) 订阅 + 事件序号连续性 ----
        ok &= WithConnection(log, bus, options, stats, engine, TimeSpan.FromSeconds(timeoutSeconds), () =>
        {
            using var client = InProcessClient(timeoutSeconds);
            client.Handshake("inproc");

            client.Send(new SubscribeMessage());
            SubscribedMessage? subscribed = client.Receive<SubscribedMessage>();
            bool local = Check(subscribed is not null, "Subscribe 应收到 Subscribed");
            if (subscribed is null) return false;

            bus.Publish(1234, IpcEventKinds.ConfigReloaded, "{\"revision\":2}");
            EventMessage? first = client.Receive<EventMessage>();
            local &= Check(first?.Seq == subscribed.NextSeq, $"首个事件序号应为 {subscribed.NextSeq}（实际 {first?.Seq}）");
            local &= Check(first?.Kind == IpcEventKinds.ConfigReloaded, $"事件类型应为 config_reloaded（实际 {first?.Kind}）");
            local &= Check(first?.Payload.ValueKind == JsonValueKind.Object, "事件应带 payload 对象");

            bus.Publish(1240, IpcEventKinds.Trigger, "{\"macroName\":\"x\"}");
            EventMessage? second = client.Receive<EventMessage>();
            local &= Check(second is not null && second.Seq == first!.Seq + 1, "后续事件序号必须严格递增");

            return local;
        });

        // ---- 3) 坏帧与坏类型：逐个回错误，连接始终可用 ----
        ok &= WithConnection(log, bus, options, stats, engine, TimeSpan.FromSeconds(timeoutSeconds), () =>
        {
            using var client = InProcessClient(timeoutSeconds);
            client.Handshake("inproc");

            bool local = true;

            client.SendRaw(new string('x', IpcProtocol.MaxLineBytes + 64));
            ErrorMessage? tooLong = client.Receive<ErrorMessage>();
            local &= Check(tooLong?.Code == IpcErrorCodes.BadFrame, $"超长行应回 EBadFrame（实际 {tooLong?.Code}）");

            client.SendRaw("{ not json ");
            local &= Check(client.Receive<ErrorMessage>()?.Code == IpcErrorCodes.BadFrame, "非法 JSON 应回 EBadFrame");

            client.SendRaw("{\"type\":\"NoSuchMessage\"}");
            local &= Check(client.Receive<ErrorMessage>()?.Code == IpcErrorCodes.UnknownMessage, "未知类型应回 EUnknownMessage");

            client.SendRaw("{\"type\":\"Hello\"}");   // 缺 protocolVersion
            local &= Check(client.Receive<ErrorMessage>()?.Code == IpcErrorCodes.BadRequest, "缺必需字段应回 EBadRequest");

            client.Send(new PingMessage("alive-1"));
            local &= Check(client.Receive<PongMessage>()?.Nonce == "alive-1", "坏帧之后连接必须仍然可用");

            client.Send(new PingMessage("alive-2"));
            local &= Check(client.Receive<PongMessage>()?.Nonce == "alive-2", "连续多类错误之后仍应可用");

            return local;
        });

        // ---- 4) 版本不匹配 → 只读降级 ----
        ok &= WithConnection(log, bus, options, stats, engine, TimeSpan.FromSeconds(timeoutSeconds), () =>
        {
            using var client = InProcessClient(timeoutSeconds);
            client.Send(new HelloMessage(IpcProtocol.Version + 998, "inproc-old"));
            HelloAckMessage? ack = client.Receive<HelloAckMessage>();

            bool local = Check(ack?.ReadOnly == true, "版本不匹配必须降级为只读");
            local &= Check(!string.IsNullOrWhiteSpace(ack?.Warning), "降级时必须给出原因");

            client.Send(new ReloadFromDiskMessage());
            local &= Check(client.Receive<ErrorMessage>()?.Code == IpcErrorCodes.ProtocolVersionMismatch,
                "只读连接上 ReloadFromDisk 应回 EProtocolVersionMismatch");

            client.Send(new SubscribeMessage());
            local &= Check(client.Receive<ErrorMessage>()?.Code == IpcErrorCodes.ProtocolVersionMismatch,
                "只读连接上 Subscribe 应回 EProtocolVersionMismatch");

            client.Send(new GetStateMessage());
            local &= Check(client.Receive<StateMessage>() is not null, "只读连接仍应允许 GetState");

            client.Send(new PingMessage("ro"));
            local &= Check(client.Receive<PongMessage>()?.Nonce == "ro", "只读连接仍应允许 Ping");

            return local;
        });

        // ---- 5) Shutdown：应答 + 转交引擎（真实进程退出由跨进程用例验证） ----
        ok &= WithConnection(log, bus, options, stats, engine, TimeSpan.FromSeconds(timeoutSeconds), () =>
        {
            using var client = InProcessClient(timeoutSeconds);
            client.Handshake("inproc");

            client.Send(new ShutdownMessage("inproc 用例"));
            bool local = Check(client.Receive<ShutdownAckMessage>()?.Accepted == true, "Shutdown 应被接受");

            // 引擎侧应当收到停止请求（本进程内只验证"转交到了"，不验证进程退出）。
            DateTime deadline = DateTime.UtcNow.AddSeconds(2);
            while (engine.ShutdownReason is null && DateTime.UtcNow < deadline) Thread.Sleep(20);
            local &= Check(engine.ShutdownReason == "inproc 用例", $"引擎应收到停止请求（实际 {engine.ShutdownReason ?? "无"}）");

            return local;
        });

        return ok;
    }

    /// <summary>建一对匿名管道、把服务端连接跑起来、执行断言、然后收摊。</summary>
    private static bool WithConnection(
        EngineLog log, IpcEventBus bus, IpcServerOptions options, IpcServerStats stats, StubEngine engine,
        TimeSpan timeout, Func<bool> body)
    {
        var serverSide = new DuplexPipe();
        var clientSide = serverSide.CreateCounterpart();

        var connection = new IpcConnection(serverSide, engine, log, bus, options, stats);
        Task serverTask = connection.RunAsync();

        try
        {
            _currentClient = clientSide;
            return body();
        }
        finally
        {
            _currentClient = null;
            clientSide.Dispose();
            serverSide.Dispose();
            connection.ForceClose();
            try { serverTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    /// <summary>当前用例要用的客户端（由 <see cref="WithConnection"/> 提供）。</summary>
    [ThreadStatic] private static DuplexPipe? _currentClient;

    private static IpcClient InProcessClient(int timeoutSeconds) =>
        new(_currentClient ?? throw new InvalidOperationException("用例没有拿到进程内管道"), timeoutSeconds);

    /// <summary>用两条单向匿名管道拼成的双向流（匿名管道在受限上下文里也能用；命名管道不行）。</summary>
    private sealed class DuplexPipe : Stream
    {
        private readonly AnonymousPipeServerStream? _serverOut;
        private readonly AnonymousPipeServerStream? _serverIn;
        private readonly AnonymousPipeClientStream? _clientOut;
        private readonly AnonymousPipeClientStream? _clientIn;
        private readonly Stream _read;
        private readonly Stream _write;

        /// <summary>服务端一侧（读 c2s、写 s2c）。</summary>
        public DuplexPipe()
        {
            _serverIn = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
            _serverOut = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            _read = _serverIn;
            _write = _serverOut;
        }

        private DuplexPipe(Stream read, Stream write, AnonymousPipeClientStream? clientIn, AnonymousPipeClientStream? clientOut)
        {
            _read = read;
            _write = write;
            _clientIn = clientIn;
            _clientOut = clientOut;
        }

        public DuplexPipe CreateCounterpart()
        {
            var clientOut = new AnonymousPipeClientStream(PipeDirection.Out, _serverIn!.GetClientHandleAsString());
            var clientIn = new AnonymousPipeClientStream(PipeDirection.In, _serverOut!.GetClientHandleAsString());
            return new DuplexPipe(clientIn, clientOut, clientIn, clientOut);
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _read.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
        public override void Flush() => _write.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _write.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _clientIn?.Dispose(); } catch { }
                try { _clientOut?.Dispose(); } catch { }
                try { _serverIn?.Dispose(); } catch { }
                try { _serverOut?.Dispose(); } catch { }
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>进程内验收用的桩引擎：只回答协议层需要的东西，不牵扯配置文件与钩子。</summary>
    private sealed class StubEngine : IIpcEngine
    {
        private readonly long _startedTicks = Environment.TickCount64;

        public string Profile => "inproc";
        public string EngineVersion => "0.0.0-inproc";
        public bool NoHook => true;
        public string ConfigDirectory => "(inproc)";
        public long Revision { get; private set; } = 1;
        public long UptimeMs => Environment.TickCount64 - _startedTicks;
        public string? ShutdownReason { get; private set; }

        public IpcMessage BuildState()
        {
            var counters = new IpcCounters(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            return new StateMessage(
                Revision,
                "(inproc)",
                true,
                Document.Clone(),
                counters,
                Array.Empty<string>(),
                false,
                true,
                null);
        }

        public IpcMessage ReloadFromDisk()
        {
            Revision++;
            return new ReloadResultMessage(Revision, true, 2, 2, Array.Empty<string>());
        }

        /// <summary>写路径的桩实现：只做"版本校验 + revision 递增 + 回改动清单"，够协议层验收用。</summary>
        public IpcMessage ApplyChanges(ApplyChangesMessage request)
        {
            if (request.BaseRevision != Revision)
            {
                return new ChangeAppliedMessage(Revision, false, Array.Empty<IpcConfigChange>(),
                    Array.Empty<string>(), false,
                    $"{IpcErrorCodes.StaleRevision}：baseRevision={request.BaseRevision}，引擎 revision={Revision}");
            }

            Document = request.Document.Clone();
            Revision++;

            // 真引擎就是"先广播事件、再回应答"，而且两者在同一条流上先后不定。
            // 这里刻意把事件先推出去并留一点时间，让进程内用例稳定地复现"事件插在应答前面"
            // —— 客户端必须按类型分发，不能假设"下一条消息就是应答"。
            Bus?.Publish(Environment.TickCount64, IpcEventKinds.ConfigApplied,
                $"{{\"revision\":{Revision},\"source\":\"stub\",\"changeCount\":1}}");
            Thread.Sleep(150);

            return new ChangeAppliedMessage(Revision, true,
                new[] { new IpcConfigChange("macro", "added", "日常 / 默认 / 宏「桩宏」", "all ctrl+alt+f1 → text") },
                Array.Empty<string>());
        }

        /// <summary>事件总线（进程内用例在建立连接前注入，用于复现事件与应答交错）。</summary>
        public IpcEventBus? Bus { get; set; }

        public IpcMessage SelectPreset(SelectPresetMessage request)
        {
            if (string.IsNullOrWhiteSpace(request.PresetId))
                return Switch(false, $"{IpcErrorCodes.NotFound}：presetId 不能为空");

            ActivePresetId = request.PresetId;
            LockedAppSetId = null;
            return Switch(true, null);
        }

        /// <summary>动作目录的桩实现：只声明一个动作，够协议层验收用。</summary>
        public IpcMessage GetActions()
        {
            var descriptor = new Kmt.Contracts.Actions.ActionDescriptor("stub_action", "桩动作", "协议层验收用", true,
                new[]
                {
                    new Kmt.Contracts.Actions.ActionFieldDescriptor("text", "文本", Kmt.Contracts.Actions.ActionFieldType.Text,
                        Required: true),
                });

            return new ActionsMessage(Kmt.Contracts.Actions.ActionContract.Version, "(inproc)",
                new[] { descriptor },
                new[]
                {
                    new Kmt.Contracts.Actions.PluginDescriptor("stub", "(inproc)", "SHA256-STUB", Kmt.Contracts.Actions.ActionContract.Version, null,
                        new[] { "stub_action" }),
                });
        }

        /// <summary>试运行的桩实现：只回一个结果，验证分派与错误码。</summary>
        public IpcMessage TryRunAction(TryRunActionMessage request)
        {
            if (!string.Equals(request.ActionId, "stub_action", StringComparison.OrdinalIgnoreCase))
            {
                return new TryRunResultMessage(false, "动作不在目录里", 0, false, IpcErrorCodes.UnknownAction);
            }

            if (!request.Parameters.GetBool("allow", true))
            {
                return new TryRunResultMessage(false, "参数校验未通过", 0, false, IpcErrorCodes.BadRequest);
            }

            TryRunCount++;
            return new TryRunResultMessage(true, "已执行", 3);
        }

        public int TryRunCount { get; private set; }

        /// <summary>全局宏开关的桩实现（M3b）：只改运行期字段、不写配置，够协议层验收用。</summary>
        public IpcMessage SetMacrosActive(SetMacrosActiveMessage request)
        {
            MacrosActive = request.Active;
            MacrosActiveSetCount++;

            Bus?.Publish(Environment.TickCount64, IpcEventKinds.MacrosActiveChanged,
                request.Active ? "{\"active\":true}" : "{\"active\":false}");

            return new MacrosActiveResultMessage(true, MacrosActive);
        }

        public bool MacrosActive { get; private set; } = true;

        public int MacrosActiveSetCount { get; private set; }

        /// <summary>录制的桩实现：真实录制只能由引擎的钩子做，桩只验证分派与状态应答。</summary>
        public IpcMessage BeginHotkeyRecording(BeginHotkeyRecordingMessage request)
        {
            RecordingActive = true;
            return new HotkeyRecordingMessage(true, true, request.TotalTimeoutMs ?? 60_000);
        }

        public IpcMessage CancelHotkeyRecording(CancelHotkeyRecordingMessage request)
        {
            RecordingActive = false;
            return new HotkeyRecordingMessage(false, true);
        }

        public bool RecordingActive { get; private set; }

        public IpcMessage SelectAppSet(SelectAppSetMessage request)
        {
            LockedAppSetId = request.AppSetId;
            return Switch(true, null);
        }

        private SwitchResultMessage Switch(bool applied, string? error) => new(
            applied,
            ActivePresetId,
            ActivePresetId is null ? null : "桩顶层",
            LockedAppSetId ?? "appset-default",
            LockedAppSetId is null ? "默认" : "桩应用套",
            LockedAppSetId is not null,
            error);

        public JsonElement Document { get; private set; } = JsonSerializer.SerializeToElement(
            new { version = PresetDocument.CurrentVersion, presets = Array.Empty<object>() });

        public string? ActivePresetId { get; private set; }

        public string? LockedAppSetId { get; private set; }

        public void RequestShutdown(string reason) => ShutdownReason = reason;
    }

    // ---------------- 工具 ----------------

    private static bool Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  [OK]   " : "  [FAIL] ") + what);
        return condition;
    }

    /// <summary>
    /// 以共享方式读日志：引擎一直开着日志文件写，独占读会拿到"文件被占用"而不是内容。
    /// </summary>
    private static IEnumerable<string> ReadSharedLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line) yield return line;
    }

    private static string StatusFilePath(string configDirectory, string profile) =>
        Path.Combine(configDirectory, profile == "default" ? StatusSnapshot.DefaultFileName : $"status.{profile}.json");

    private static string SessionMarkerPath(string configDirectory, string profile) =>
        Path.Combine(configDirectory, $"session-current.{profile}.json");

    private static bool WaitForExit(int processId, TimeSpan timeout)
    {
        if (processId <= 0) return false;

        try
        {
            using var process = Process.GetProcessById(processId);
            return process.WaitForExit((int)timeout.TotalMilliseconds);
        }
        catch (ArgumentException)
        {
            return true;   // 进程已经不在了
        }
    }

    private static IpcClient Connect(string configDirectory, string profile, int timeoutSeconds)
    {
        var client = new IpcClient(IpcProtocol.PipeNameFor(profile), timeoutSeconds);
        client.Connect();
        return client;
    }

    /// <summary>极简 IPC 客户端：一行一条 JSON，读写都带超时（用例失败时不能把整个验收挂住）。</summary>
    private sealed class IpcClient : IDisposable
    {
        private readonly NamedPipeClientStream? _pipe;
        private readonly Stream _stream;
        private readonly StreamWriter _writer;
        private readonly StreamReader _reader;

        public IpcClient(string pipeName, int timeoutSeconds)
        {
            _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
            _stream = _pipe;
            // 注意：AutoFlush 不能在构造里设 —— 赋值它会立刻 Flush，而此时管道还没连接，
            // 结果是构造阶段就抛 "Pipe hasn't been connected yet"（曾经的真实现象）。
            _writer = new StreamWriter(_stream, new UTF8Encoding(false)) { NewLine = "\n" };
            _reader = new StreamReader(_stream, new UTF8Encoding(false));
            TimeoutSeconds = timeoutSeconds;
        }

        /// <summary>进程内验收用：直接跑在给定的双向流上（匿名管道）。</summary>
        public IpcClient(Stream duplex, int timeoutSeconds)
        {
            _pipe = null;
            _stream = duplex;
            _writer = new StreamWriter(_stream, new UTF8Encoding(false)) { NewLine = "\n" };
            _reader = new StreamReader(_stream, new UTF8Encoding(false));
            TimeoutSeconds = timeoutSeconds;
        }

        public int TimeoutSeconds { get; }

        public void Connect() => _pipe?.Connect(TimeoutSeconds * 1000);

        public void Send(IpcMessage message) => SendRaw(IpcCodec.Encode(message));

        /// <summary>
        /// 写完立刻 Flush。**不要靠 AutoFlush**：在构造器里赋 AutoFlush=true 会立刻 Flush 而管道还没连接
        /// （抛 "Pipe hasn't been connected yet"），而把 Flush 留到别处又会出现"写进了缓冲、服务端收不到"。
        /// 显式 Flush 一次把这两个坑都堵上。
        /// </summary>
        public void SendRaw(string line)
        {
            _writer.Write(line + "\n");
            _writer.Flush();
        }

        public void Handshake(string profile)
        {
            Send(new HelloMessage(IpcProtocol.Version, "Kmt.Stability.Harness/ipc"));
            HelloAckMessage? ack = Receive<HelloAckMessage>();
            if (ack is null || ack.ReadOnly) throw new InvalidOperationException("握手失败或连接被降级为只读：" + profile);
        }

        public string ReceiveRaw()
        {
            var task = _reader.ReadLineAsync();
            if (!task.Wait(TimeSpan.FromSeconds(TimeoutSeconds)))
                throw new TimeoutException($"等待引擎应答超时（{TimeoutSeconds} 秒）");

            return task.Result ?? throw new IOException("管道已被对端关闭");
        }

        /// <summary>
        /// 等一条指定类型的消息。
        ///
        /// **订阅之后，事件可以在任何时候插进来**（协议就是这么定的：事件与应答是同一条流）。
        /// 所以这里不能"期待 A 收到 B 就丢掉 B" —— 那会把紧随其后的应答也一起吃错位，
        /// 表现为"ApplyChanges 应收到 ChangeApplied"失败、而真正的应答在下一次读里冒出来。
        /// 现在的做法：事件收进 <see cref="Events"/>，其它类型先缓存，直到等到目标类型或超时。
        /// </summary>
        public T? Receive<T>() where T : IpcMessage
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i] is T buffered)
                {
                    _pending.RemoveAt(i);
                    return buffered;
                }
            }

            var deadline = DateTime.UtcNow.AddSeconds(TimeoutSeconds);

            while (DateTime.UtcNow < deadline)
            {
                string line = ReceiveRaw();
                IpcDecodeResult decoded = IpcCodec.Decode(line);
                if (!decoded.Ok)
                    throw new InvalidOperationException($"收到无法解码的应答：{decoded.ErrorCode} {decoded.ErrorMessage}（原文 {Trim(line)}）");

                if (decoded.Message is T typed) return typed;

                if (decoded.Message is EventMessage evt)
                {
                    Events.Add(evt);
                    continue;
                }

                _pending.Add(decoded.Message!);
                Console.WriteLine($"  [提示] 期待 {typeof(T).Name}，先收到 {decoded.Message!.Type}（已缓存，稍后可取）");
            }

            Console.WriteLine($"  [提示] 等待 {typeof(T).Name} 超时（{TimeoutSeconds} 秒）");
            return null;
        }

        /// <summary>订阅期间收到的事件（由 <see cref="Receive{T}"/> 顺手收集）。</summary>
        public List<EventMessage> Events { get; } = new();

        /// <summary>在已收到的事件里找一条（找不到返回 null）—— 避免"事件必须正好是下一条消息"的脆弱假设。</summary>
        public EventMessage? FindEvent(string kind) =>
            Events.FirstOrDefault(e => string.Equals(e.Kind, kind, StringComparison.Ordinal));

        private readonly List<IpcMessage> _pending = new();

        private static string Trim(string text) => text.Length <= 200 ? text : text[..200] + "…";

        public void Dispose()
        {
            try { _writer.Dispose(); } catch { }
            try { _reader.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
        }
    }
}
