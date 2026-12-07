using System.Diagnostics;

namespace Kmt.Infrastructure.Diagnostics;

/// <summary>
/// 单调时钟：触发判定与看门狗都需要"不受系统时间调整影响"的时间戳。
/// 旧实现用 <c>DateTime.Now</c> 做防抖，遇到时间同步/夏令时会失真。
/// </summary>
public static class MonotonicClock
{
    private static readonly long OriginTicks = Stopwatch.GetTimestamp();
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

    /// <summary>自进程启动以来的毫秒数。</summary>
    public static long NowMs => (long)((Stopwatch.GetTimestamp() - OriginTicks) * TicksToMs);

    /// <summary>原始时间戳，用于测量极短耗时（避免取整损失）。</summary>
    public static long RawTicks => Stopwatch.GetTimestamp();

    /// <summary>把时间戳差值换算成微秒。</summary>
    public static double TicksToMicroseconds(long ticks) => ticks * 1_000_000.0 / Stopwatch.Frequency;
}
