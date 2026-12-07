using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kmt.Infrastructure.Diagnostics;

/// <summary>一次引擎运行（一个"会话"）的汇总记录。</summary>
public sealed record SessionRecord(
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("startedAt")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("endedAt")] DateTimeOffset EndedAt,
    [property: JsonPropertyName("uptimeSeconds")] double UptimeSeconds,
    [property: JsonPropertyName("keyEvents")] long KeyEvents,
    [property: JsonPropertyName("triggersFired")] long TriggersFired,
    [property: JsonPropertyName("hookInstalls")] long HookInstalls,
    [property: JsonPropertyName("hookReinstalls")] long HookReinstalls,
    [property: JsonPropertyName("slowCallbacks")] long SlowCallbacks,
    [property: JsonPropertyName("maxCallbackMicros")] double MaxCallbackMicros,
    [property: JsonPropertyName("stateResets")] long StateResets,
    [property: JsonPropertyName("keyUpsWithoutDown")] long KeyUpsWithoutDown,
    [property: JsonPropertyName("matchRejections")] long MatchRejections,
    [property: JsonPropertyName("configSource")] string? ConfigSource,
    [property: JsonPropertyName("endedBy")] string? EndedBy = null,
    // 0.2.0（M3/S6）：计划内重装与 stateResets 拆分。历史记录里也要能解释它们，
    // 否则 --report 里那 300 次"计划内重装"和"切套 vs 钩子重装"仍然无处归因。
    [property: JsonPropertyName("hookPlannedReinstalls")] long HookPlannedReinstalls = 0,
    [property: JsonPropertyName("stateResetsByInvalidation")] long StateResetsByInvalidation = 0,
    [property: JsonPropertyName("stateResetsByAppSetSwitch")] long StateResetsByAppSetSwitch = 0);

/// <summary>
/// 会话历史：每次引擎停止时追加一行汇总。
///
/// 为什么需要它：验收要求的是"长时间挂机不出现静默失效"，但没人能保证一次连续跑满 24–72 小时
/// （重启、关机、崩溃都会打断）。把每次运行的汇总累积下来，"累计 X 小时、0 次重装"同样构成证据，
/// 而且比单次长跑更能反映日常使用下的真实情况。
/// </summary>
public static class SessionHistoryStore
{
    public const string FileName = "soak-history.jsonl";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static string PathFor(string directory) => Path.Combine(directory, FileName);

    /// <summary>
    /// 正在运行的会话标记（会话开始时写入，之后随每次状态写入刷新进度，正常停止时删除）。
    /// 进度字段不是装饰：引擎被强杀（断电、被任务管理器结束、关机来不及收尾）时，
    /// 这个标记里的"最后一次快照"是唯一能说明"跑到哪儿了"的线索，下次启动会按它补记一条记录。
    /// </summary>
    public sealed record RunningSession(
        [property: JsonPropertyName("profile")] string Profile,
        [property: JsonPropertyName("processId")] int ProcessId,
        [property: JsonPropertyName("startedAt")] DateTimeOffset StartedAt,
        [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt = null,
        [property: JsonPropertyName("uptimeSeconds")] double UptimeSeconds = 0,
        [property: JsonPropertyName("keyEvents")] long KeyEvents = 0,
        [property: JsonPropertyName("triggersFired")] long TriggersFired = 0,
        [property: JsonPropertyName("hookInstalls")] long HookInstalls = 0,
        [property: JsonPropertyName("hookReinstalls")] long HookReinstalls = 0,
        [property: JsonPropertyName("slowCallbacks")] long SlowCallbacks = 0,
        [property: JsonPropertyName("maxCallbackMicros")] double MaxCallbackMicros = 0,
        [property: JsonPropertyName("stateResets")] long StateResets = 0,
        [property: JsonPropertyName("keyUpsWithoutDown")] long KeyUpsWithoutDown = 0,
        [property: JsonPropertyName("matchRejections")] long MatchRejections = 0,
        [property: JsonPropertyName("configSource")] string? ConfigSource = null,
        // 0.2.0（M3）：计划内重装单列之后，历史记录也要能解释它，否则 --report 里那 300 次重装仍无处归因。
        [property: JsonPropertyName("hookPlannedReinstalls")] long HookPlannedReinstalls = 0,
        // 0.2.0（S6）：stateResets 的拆分（旧 stateResets 仍等于两者之和）。
        [property: JsonPropertyName("stateResetsByInvalidation")] long StateResetsByInvalidation = 0,
        [property: JsonPropertyName("stateResetsByAppSetSwitch")] long StateResetsByAppSetSwitch = 0,
        // 0.2.0（S9）：进程启动时间。只靠 pid 判断"上一场还活着"会被 PID 复用骗到，
        // 于是明明已经死掉的会话被当成活的、一整段时长既不进历史也不算未正常结束。
        // 旧标记没有这个字段（= 0）→ 跳过校验，行为与 0.1.5 一致。
        [property: JsonPropertyName("processStartTicks")] long ProcessStartTicks = 0);

    private static string RunningPathFor(string directory, string profile) =>
        Path.Combine(directory, $"session-current.{profile}.json");

    /// <summary>会话开始时写入标记（同时把上一次未正常结束的会话按快照补记）。</summary>
    /// <param name="processStartTicks">
    /// 进程启动时间（UTC ticks）。传 0 表示不做 PID 复用校验（旧调用方与用例的行为）。
    /// </param>
    public static void MarkRunning(
        string directory, string profile, int processId, DateTimeOffset startedAt, long processStartTicks = 0)
    {
        try
        {
            Directory.CreateDirectory(directory);
            RecoverAbandoned(directory, profile);

            var marker = new RunningSession(profile, processId, startedAt)
            {
                ProcessStartTicks = processStartTicks,
            };
            WriteRunningMarker(directory, profile, marker);
        }
        catch
        {
            // 标记写不了不影响运行
        }
    }

    /// <summary>
    /// 写会话标记（S9：temp + 原子改名，写到一半被杀不会留下半截 JSON）。
    /// 0.1.5 用 <c>File.WriteAllText</c> 直接覆盖：崩溃后留半截 JSON，读回来整体 catch 成 null，
    /// 那段时长既不进历史也不会被标"未正常结束"。
    /// </summary>
    private static void WriteRunningMarker(string directory, string profile, RunningSession marker)
    {
        string path = RunningPathFor(directory, profile);
        string temp = path + ".tmp";

        File.WriteAllText(temp, JsonSerializer.Serialize(marker, WriteOptions));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>随状态写入刷新标记里的进度（0.2.0 起由 R1 节流到每 30 秒一次）。</summary>
    public static void UpdateRunning(
        string directory, string profile, int processId, DateTimeOffset startedAt, StatusSnapshot snapshot,
        long processStartTicks = 0)
    {
        try
        {
            var marker = new RunningSession(
                profile, processId, startedAt,
                snapshot.WrittenAt,
                snapshot.UptimeSeconds,
                snapshot.KeyEvents,
                snapshot.TriggersFired,
                snapshot.HookInstalls,
                snapshot.HookReinstalls,
                snapshot.SlowCallbacks,
                snapshot.MaxCallbackMicros,
                snapshot.StateResets,
                snapshot.KeyUpsWithoutDown,
                snapshot.MatchRejections,
                snapshot.ConfigSource)
            {
                ProcessStartTicks = processStartTicks,
                HookPlannedReinstalls = snapshot.HookPlannedReinstalls,
                StateResetsByInvalidation = snapshot.StateResetsByInvalidation,
                StateResetsByAppSetSwitch = snapshot.StateResetsByAppSetSwitch,
            };

            WriteRunningMarker(directory, profile, marker);
        }
        catch
        {
            // 刷新失败不影响运行；标记里还留着上一次的进度
        }
    }

    /// <summary>
    /// 上一次会话若是被强行结束（进程已不存在且有进度），把它按最后一次快照补记成一条记录，
    /// 再让新会话覆盖标记 —— 否则这台机器的累计时长会因为每次断电/强杀而白白少一段。
    /// </summary>
    private static void RecoverAbandoned(string directory, string profile)
    {
        var previous = TryReadRunning(directory, profile);
        if (previous is null || previous.UptimeSeconds <= 0) return;
        if (IsProcessAlive(previous.ProcessId, previous.ProcessStartTicks)) return;

        // 0.2.0（A1）：按 startedAt 去重。0.1.5 里 Stop() 的记账排在所有技术清理之后，而且
        // 状态定时器会在 ClearRunning 之后把标记写回来 —— 于是同一场会被记两遍（实测 6 场、
        // 重复计入 164.2 小时）。这里兜住"记录已写过、标记却还在"的那一半。
        if (HasRecordStartedAt(directory, profile, previous.StartedAt))
        {
            return;
        }

        var record = new SessionRecord(
            previous.Profile,
            previous.StartedAt,
            previous.UpdatedAt ?? previous.StartedAt.AddSeconds(previous.UptimeSeconds),
            previous.UptimeSeconds,
            previous.KeyEvents,
            previous.TriggersFired,
            previous.HookInstalls,
            previous.HookReinstalls,
            previous.SlowCallbacks,
            previous.MaxCallbackMicros,
            previous.StateResets,
            previous.KeyUpsWithoutDown,
            previous.MatchRejections,
            previous.ConfigSource,
            "未正常结束（按最后一次状态快照补记）",
            previous.HookPlannedReinstalls,
            previous.StateResetsByInvalidation,
            previous.StateResetsByAppSetSwitch);

        TryAppend(directory, record);
    }

    /// <summary>会话正常结束时删除标记。</summary>
    public static void ClearRunning(string directory, string profile)
    {
        try
        {
            string path = RunningPathFor(directory, profile);
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删不掉不影响退出
        }
    }

    /// <summary>历史里是否已经有 <paramref name="startedAt"/> 这一场的记录（0.2.0 A1 的去重依据）。</summary>
    private static bool HasRecordStartedAt(string directory, string profile, DateTimeOffset startedAt)
    {
        foreach (SessionRecord record in Read(directory, profile))
        {
            // DateTimeOffset 的 == 比较的是瞬时点，正好就是我们要的"同一场"。
            if (record.StartedAt == startedAt) return true;
        }

        return false;
    }

    private static RunningSession? TryReadRunning(string directory, string profile)
    {
        try
        {
            string path = RunningPathFor(directory, profile);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<RunningSession>(File.ReadAllText(path), ReadOptions);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsProcessAlive(int processId, long expectedStartTicks = 0)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            if (process.HasExited) return false;

            // S9：PID 复用校验。同一个 pid 换了个进程（启动时间对不上）就等于"上一场已经不在"，
            // 否则那段时长会永远卡在"看起来还在跑"的状态里。
            if (expectedStartTicks > 0)
            {
                long actual = process.StartTime.ToUniversalTime().Ticks;
                if (Math.Abs(actual - expectedStartTicks) > TimeSpan.TicksPerSecond) return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 描述"当前会话"的状态：正在运行、还是上一次被强行结束而没留下累计记录。
    /// 对被强行结束的会话，累计时长与计数是缺失的 —— 不把它标出来，报告会显得像什么都没发生过。
    /// </summary>
    public static string DescribeCurrent(string directory, string profile)
    {
        var running = TryReadRunning(directory, profile);
        if (running is null) return "";

        if (IsProcessAlive(running.ProcessId))
        {
            double minutes = (DateTimeOffset.Now - running.StartedAt).TotalMinutes;
            return $"[进行中] 有一场会话正在运行：pid {running.ProcessId}，自 {running.StartedAt:yyyy-MM-dd HH:mm:ss} 起，已 {minutes:F1} 分钟（尚未计入累计）";
        }

        return $"[注意] 上一次会话未正常结束（被强制结束或系统断电）：pid {running.ProcessId}，开始于 {running.StartedAt:yyyy-MM-dd HH:mm:ss}。" +
               (running.UptimeSeconds > 0
                   ? $"最后一次状态快照：{running.UpdatedAt:yyyy-MM-dd HH:mm:ss}，已运行 {running.UptimeSeconds / 60.0:F1} 分钟、" +
                     $"按键 {running.KeyEvents}、触发 {running.TriggersFired}、重装 {running.HookReinstalls}；" +
                     "该次的时长与计数未计入累计，引擎下次启动时会按这份快照补记一条（标记为『按最后一次状态快照补记』）。"
                   : "该次的时长与计数没有计入累计（日志里也不会有 ENGINE_STOP 行）—— 这也正是它被标出来的原因。");
    }

    /// <summary>追加一条会话记录。失败不影响引擎退出流程。</summary>
    public static bool TryAppend(string directory, SessionRecord record)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string line = JsonSerializer.Serialize(record, WriteOptions);
            File.AppendAllText(PathFor(directory), line + Environment.NewLine);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static List<SessionRecord> Read(string directory, string? profile = null)
    {
        var records = new List<SessionRecord>();
        string path = PathFor(directory);

        try
        {
            if (!File.Exists(path)) return records;

            foreach (string line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var record = JsonSerializer.Deserialize<SessionRecord>(line, ReadOptions);
                    if (record is null) continue;
                    if (profile is not null && !string.Equals(record.Profile, profile, StringComparison.OrdinalIgnoreCase)) continue;
                    records.Add(record);
                }
                catch (JsonException)
                {
                    // 单行损坏不影响其余记录
                }
            }
        }
        catch
        {
            // 读不到就当作没有历史
        }

        return records;
    }

    /// <summary>把历史汇总成人类可读的一段话，供 --report 输出。</summary>
    public static string Summarize(string directory, string? profile, IReadOnlyList<SessionRecord> records)
    {
        var builder = new System.Text.StringBuilder();
        string scope = profile is null ? "全部实例" : $"实例 {profile}";

        builder.AppendLine($"===== 累计挂机记录（{scope}）=====");

        string current = profile is null ? "" : DescribeCurrent(directory, profile);
        if (current.Length > 0)
        {
            builder.AppendLine(current);
            builder.AppendLine();
        }

        if (records.Count == 0)
        {
            builder.AppendLine("(尚无已正常结束的会话；每次引擎正常停止都会追加一条，用于把多次短时运行累计成长时间证据)");
            return builder.ToString();
        }

        double totalHours = records.Sum(r => r.UptimeSeconds) / 3600.0;
        long totalReinstalls = records.Sum(r => r.HookReinstalls);
        long totalSlow = records.Sum(r => r.SlowCallbacks);
        long totalKeyEvents = records.Sum(r => r.KeyEvents);
        long totalTriggers = records.Sum(r => r.TriggersFired);
        double worstCallback = records.Count == 0 ? 0 : records.Max(r => r.MaxCallbackMicros);
        var first = records.MinBy(r => r.StartedAt)!;
        var last = records.MaxBy(r => r.EndedAt)!;

        builder.AppendLine($"会话次数        : {records.Count}");
        builder.AppendLine($"累计时长        : {totalHours:F2} 小时（{first.StartedAt:yyyy-MM-dd HH:mm} 起，至 {last.EndedAt:yyyy-MM-dd HH:mm}）");
        builder.AppendLine($"累计按键事件    : {totalKeyEvents}");
        builder.AppendLine($"累计触发        : {totalTriggers}");
        builder.AppendLine($"累计钩子重装    : {totalReinstalls}");
        builder.AppendLine($"累计慢回调      : {totalSlow}");
        builder.AppendLine($"历史最长回调    : {worstCallback:F0} 微秒");
        builder.AppendLine();
        builder.AppendLine(totalReinstalls == 0
            ? $"[PASS] 累计 {totalHours:F2} 小时内钩子从未被系统摘除（重装 0 次）"
            : $"[WARN] 累计出现 {totalReinstalls} 次钩子重装，请查看日志中的 HOOK_REINSTALLED 行确认原因");

        return builder.ToString();
    }
}
