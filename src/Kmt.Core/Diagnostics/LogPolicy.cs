namespace Kmt.Core.Diagnostics;

/// <summary>
/// 日志清理策略（0.2.1 本地增量）：**按天**与**按占用**两条并存，任一条超限就删，<c>0</c> 表示关掉该条。
///
/// 为什么策略判定放在 Core：这里决定的是"删哪些文件"，删错了就是用户排查问题时证据没了。
/// 纯函数（给定文件清单 + 当前时间 → 要删的清单）可以在零依赖测试里逐条钉住；
/// 真实的枚举、删除与容错交给引擎与界面各自的 IO 层。
/// </summary>
public readonly record struct LogCleanupPolicy(int RetainDays, long MaxBytes)
{
    /// <summary>保留天数的默认值（0.2.1：从旧默认 14 天收敛到 7 天——日常排障够用，也不再长期堆盘）。</summary>
    public const int DefaultRetainDays = 7;

    /// <summary>保留天数的上限：再长的保留期已经失去"排查最近问题"的意义。</summary>
    public const int MaxRetainDays = 3650;

    /// <summary>占用上限的默认值（MB）。一进程一天正常约 100–200 KB，20 MB 实际是给"日志风暴"兜底。</summary>
    public const int DefaultMaxMB = 20;

    /// <summary>占用上限的允许最大值（MB）。</summary>
    public const int MaxMaxMB = 20480;

    public static LogCleanupPolicy Default => new(DefaultRetainDays, ToBytes(DefaultMaxMB));

    /// <summary>是否按天数清理。</summary>
    public bool CleansByAge => RetainDays > 0;

    /// <summary>是否按占用清理。</summary>
    public bool CleansBySize => MaxBytes > 0;

    /// <summary>把配置里的两个整数（天数 / MB）收敛成合法策略。</summary>
    public static LogCleanupPolicy FromSettings(int retainDays, int maxMB) =>
        new(ClampRetainDays(retainDays), ToBytes(ClampMaxMB(maxMB)));

    public static int ClampRetainDays(int days) => Math.Clamp(days, 0, MaxRetainDays);

    public static int ClampMaxMB(int maxMB) => Math.Clamp(maxMB, 0, MaxMaxMB);

    public static long ToBytes(int maxMB) => ClampMaxMB(maxMB) * 1024L * 1024L;

    /// <summary>给日志与界面用的一句话描述（不含路径）。</summary>
    public string Describe()
    {
        string age = CleansByAge ? $"保留 {RetainDays} 天" : "不按天数清理";
        string size = CleansBySize ? $"上限 {LogCleanupPlanner.FormatBytes(MaxBytes)}" : "不按占用清理";
        return age + " / " + size;
    }
}

/// <summary>一个待判定的日志文件。<c>IsCurrentDay</c> 为真表示"今天正在写的那个"——**永不被删**。</summary>
public readonly record struct LogFileInfo(string FullPath, DateTime LastWriteTime, long Length, bool IsCurrentDay);

/// <summary>
/// 一次清理的判定结果。<see cref="Deletions"/> 是按"从旧到新"排好的待删清单；
/// <see cref="StillOverBudget"/> 表示"能删的都删了还是超上限"（当天文件自己就太大）。
/// </summary>
public sealed record LogCleanupPlan(
    IReadOnlyList<LogFileInfo> Deletions,
    long TotalBytes,
    long DeletedBytes,
    int FileCount,
    bool StillOverBudget)
{
    /// <summary>清理后预计占用的字节数。</summary>
    public long KeptBytes => Math.Max(0, TotalBytes - DeletedBytes);
}

/// <summary>日志文件名与策略判定（纯逻辑，不碰文件系统）。</summary>
public static class LogCleanupPlanner
{
    /// <summary>
    /// 从 <c>{prefix}-yyyyMMdd.log</c> 里取出日期。取不到就返回 false —— 调用方应退化成
    /// "按最后写入时间判断是不是今天"，而不是把不可识别的名字当成可以删的。
    /// </summary>
    public static bool TryParseDate(string fileName, string prefix, out DateOnly date)
    {
        date = default;

        string head = prefix + "-";
        if (!fileName.StartsWith(head, StringComparison.OrdinalIgnoreCase)) return false;
        if (!fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return false;

        int start = head.Length;
        int length = fileName.Length - head.Length - 4;
        if (length != 8) return false;

        for (int i = 0; i < 8; i++)
        {
            if (!char.IsAsciiDigit(fileName[start + i])) return false;
        }

        int year = int.Parse(fileName.AsSpan(start, 4));
        int month = int.Parse(fileName.AsSpan(start + 4, 2));
        int day = int.Parse(fileName.AsSpan(start + 6, 2));

        if (month is < 1 or > 12) return false;
        if (day < 1 || day > DateTime.DaysInMonth(year, month)) return false;

        date = new DateOnly(year, month, day);
        return true;
    }

    /// <summary>
    /// 判定要删哪些文件。规则（顺序固定，与界面文案一致）：
    ///  1. 永不动"当天"的文件（按文件名日期判断，取不到时退化看最后写入时间）；
    ///  2. 按天数：最后写入时间早于 <c>今天 - RetainDays</c> 的标记删除；
    ///  3. 按占用：剩余总量仍超 <c>MaxBytes</c> 时，继续从最旧的非当天文件删，直到达标；
    ///  4. 两条都关（都是 0）就什么都不删。
    /// </summary>
    public static LogCleanupPlan Plan(IEnumerable<LogFileInfo> files, LogCleanupPolicy policy, DateTime now)
    {
        var ordered = files
            .Where(file => file.FullPath.Length > 0)
            .OrderBy(file => file.LastWriteTime)
            .ThenBy(file => file.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        long totalBytes = 0;
        foreach (LogFileInfo file in ordered) totalBytes += Math.Max(0, file.Length);

        var deletions = new List<LogFileInfo>();
        var marked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long deletedBytes = 0;

        if (policy.CleansByAge)
        {
            DateTime cutoff = now.Date.AddDays(-policy.RetainDays);
            foreach (LogFileInfo file in ordered)
            {
                if (file.IsCurrentDay) continue;
                if (file.LastWriteTime >= cutoff) continue;
                if (!marked.Add(file.FullPath)) continue;
                deletions.Add(file);
                deletedBytes += Math.Max(0, file.Length);
            }
        }

        if (policy.CleansBySize)
        {
            long remaining = totalBytes - deletedBytes;
            foreach (LogFileInfo file in ordered)
            {
                if (remaining <= policy.MaxBytes) break;
                if (file.IsCurrentDay) continue;
                if (!marked.Add(file.FullPath)) continue;
                deletions.Add(file);
                long length = Math.Max(0, file.Length);
                deletedBytes += length;
                remaining -= length;
            }
        }

        bool overBudget = policy.CleansBySize && totalBytes - deletedBytes > policy.MaxBytes;
        return new LogCleanupPlan(deletions, totalBytes, deletedBytes, ordered.Count, overBudget);
    }

    /// <summary>字节数的人话形式（日志行与界面共用同一口径）。</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return kb.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return mb.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " MB";
        return (mb / 1024.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " GB";
    }
}
