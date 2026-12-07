using System.Text.Json;
using Kmt.Infrastructure.Diagnostics;

namespace Kmt.Stability.Harness;

/// <summary>
/// 会话记账自检（0.2.0 层 2 的 A1）。
///
/// 0.1.5 的两个真实形状在这里被钉住：
///   1. "正常结束 → 落一条记录 + 删标记"；
///   2. "记录已经写过、标记却还在"（旧版 Stop 记账排在清理之后 + 状态定时器把标记写回来）
///      → 下次启动**不得**再补记一条，否则同一场被记两遍（实测虚高 82.1 小时）。
/// 另外覆盖"确实被强杀"的那条正常补记路径，确保去重没有把该记的也丢掉。
/// </summary>
internal static class HistoryTests
{
    private const string Profile = "a1test";

    private static readonly DateTimeOffset T0 = new(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));

    public static int Run(string configDir)
    {
        int failures = 0;

        CaseNormalClose(configDir, ref failures);
        CaseDuplicateSuppressed(configDir, ref failures);
        CaseAbandonedRecovered(configDir, ref failures);
        CaseMarkerIsAtomic(configDir, ref failures);
        CasePidReuseRejected(configDir, ref failures);

        Console.WriteLine(failures == 0 ? "HISTORY: PASS" : $"HISTORY: FAIL（{failures} 项）");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>正常结束：一条记录 + 标记被删。</summary>
    private static void CaseNormalClose(string configDir, ref int failures)
    {
        string dir = FreshDir(configDir, "a1-normal");

        SessionHistoryStore.MarkRunning(dir, Profile, Environment.ProcessId, T0);
        Check(ref failures, File.Exists(MarkerPath(dir)), "会话开始时应当写入标记文件");

        SessionHistoryStore.TryAppend(dir, Record(T0, "正常停止"));
        SessionHistoryStore.ClearRunning(dir, Profile);

        Check(ref failures, !File.Exists(MarkerPath(dir)), "正常结束后标记文件应当被删除");
        Check(ref failures, SessionHistoryStore.Read(dir, Profile).Count == 1,
            "正常结束应当恰好留下 1 条记录");
    }

    /// <summary>记录已写过、标记却还在 → 补记必须去重（0.1.5 的重复记账形状）。</summary>
    private static void CaseDuplicateSuppressed(string configDir, ref int failures)
    {
        string dir = FreshDir(configDir, "a1-dup");

        // 上一次运行：标记写下后进程被强杀，但 Stop 已经成功记账（0.1.5 的顺序问题）。
        SessionHistoryStore.MarkRunning(dir, Profile, Environment.ProcessId, T0);
        SessionHistoryStore.TryAppend(dir, Record(T0, "托盘退出"));

        // 下次启动：标记仍在、进程已不在 → 0.1.5 会再记一条。
        SessionHistoryStore.MarkRunning(dir, Profile, int.MaxValue, T0.AddHours(2));

        List<SessionRecord> records = SessionHistoryStore.Read(dir, Profile);
        Check(ref failures, records.Count == 1,
            $"同一场不得重复记账（实测 {records.Count} 条，应为 1 条）");
        Check(ref failures, records.Count == 0 || records[0].StartedAt == T0, "保留下来的应当是原始那条记录");
    }

    /// <summary>确实被强杀（没有对应记录）→ 仍然按最后一次快照补记一条。</summary>
    private static void CaseAbandonedRecovered(string configDir, ref int failures)
    {
        string dir = FreshDir(configDir, "a1-abandoned");

        // 标记里的进程号必须是一个**确定已不存在**的进程，否则"上一次还活着"会把补记挡住。
        SessionHistoryStore.MarkRunning(dir, Profile, int.MaxValue, T0);
        SessionHistoryStore.UpdateRunning(dir, Profile, int.MaxValue, T0, FakeSnapshot(120, 900));

        SessionHistoryStore.MarkRunning(dir, Profile, int.MaxValue, T0.AddHours(2));

        List<SessionRecord> records = SessionHistoryStore.Read(dir, Profile);
        Check(ref failures, records.Count == 1, $"未正常结束的那一场应当补记 1 条（实测 {records.Count} 条）");
        if (records.Count == 1)
        {
            Check(ref failures, Math.Abs(records[0].UptimeSeconds - 120) < 0.001,
                $"补记的时长应取自最后一次快照（实测 {records[0].UptimeSeconds}）");
            Check(ref failures, records[0].KeyEvents == 900,
                $"补记的按键数应取自最后一次快照（实测 {records[0].KeyEvents}）");
            Check(ref failures, records[0].EndedBy?.Contains("未正常结束") == true,
                $"补记的结束原因应当标明未正常结束（实测 {records[0].EndedBy}）");
        }
    }

    /// <summary>S9：标记用 temp + 原子改名写，不留半截文件。</summary>
    private static void CaseMarkerIsAtomic(string configDir, ref int failures)
    {
        string dir = FreshDir(configDir, "a1-atomic");

        SessionHistoryStore.MarkRunning(dir, Profile, Environment.ProcessId, T0);
        SessionHistoryStore.UpdateRunning(dir, Profile, Environment.ProcessId, T0, FakeSnapshot(60, 100));

        Check(ref failures, File.Exists(MarkerPath(dir)), "标记应当存在");
        Check(ref failures, !File.Exists(MarkerPath(dir) + ".tmp"),
            "写完标记后不应残留 .tmp（原子改名的意义就在这里：要么旧文件、要么新文件）");
    }

    /// <summary>
    /// S9：PID 复用校验。同一个 pid 换了进程（启动时间对不上）就等于"上一场已经不在"，
    /// 否则那段时长会永远卡在"看起来还在跑"的状态里；反过来说，pid 与启动时间都对得上时
    /// 必须**不**补记（那说明上一次会话确实还在跑）。
    /// </summary>
    private static void CasePidReuseRejected(string configDir, ref int failures)
    {
        long realStartTicks;
        using (var self = System.Diagnostics.Process.GetCurrentProcess())
        {
            realStartTicks = self.StartTime.ToUniversalTime().Ticks;
        }

        // 对照：pid 与启动时间都匹配 → 不补记。
        string aliveDir = FreshDir(configDir, "a1-alive");
        SessionHistoryStore.MarkRunning(aliveDir, Profile, Environment.ProcessId, T0, realStartTicks);
        SessionHistoryStore.UpdateRunning(aliveDir, Profile, Environment.ProcessId, T0, FakeSnapshot(60, 100), realStartTicks);
        SessionHistoryStore.MarkRunning(aliveDir, Profile, Environment.ProcessId, T0.AddHours(2), realStartTicks);
        Check(ref failures, SessionHistoryStore.Read(aliveDir, Profile).Count == 0,
            "会话确实还在跑（pid 与启动时间都对得上）时不得补记");

        // 正题：同一个 pid、但启动时间对不上 → 必须补记。
        string reusedDir = FreshDir(configDir, "a1-reused");
        long wrongStartTicks = realStartTicks - TimeSpan.TicksPerHour;
        SessionHistoryStore.MarkRunning(reusedDir, Profile, Environment.ProcessId, T0, wrongStartTicks);
        SessionHistoryStore.UpdateRunning(reusedDir, Profile, Environment.ProcessId, T0, FakeSnapshot(60, 100), wrongStartTicks);
        SessionHistoryStore.MarkRunning(reusedDir, Profile, int.MaxValue, T0.AddHours(2));

        List<SessionRecord> records = SessionHistoryStore.Read(reusedDir, Profile);
        Check(ref failures, records.Count == 1,
            $"PID 被复用（启动时间对不上）时应当补记上一场（实测 {records.Count} 条）");
    }

    private static SessionRecord Record(DateTimeOffset startedAt, string endedBy) =>        new(Profile, startedAt, startedAt.AddMinutes(5), 300, 1234, 5, 1, 0, 0, 0, 0, 0, 0, null, endedBy);

    /// <summary>构造一份只填了判读必需字段的状态快照（其余字段保持默认）。</summary>
    private static StatusSnapshot FakeSnapshot(double uptimeSeconds, long keyEvents) => new()
    {
        Profile = Profile,
        WrittenAt = T0.AddSeconds(uptimeSeconds),
        UptimeSeconds = uptimeSeconds,
        KeyEvents = keyEvents,
    };

    private static string FreshDir(string configDir, string name)
    {
        string dir = Path.Combine(configDir, name);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string MarkerPath(string dir) => Path.Combine(dir, $"session-current.{Profile}.json");

    private static void Check(ref int failures, bool ok, string message)
    {
        Console.WriteLine((ok ? "[OK]   " : "[FAIL] ") + message);
        if (!ok) failures++;
    }
}
