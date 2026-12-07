using System.Diagnostics;
using Kmt.Infrastructure.Diagnostics;

namespace Kmt.Stability.Harness;

/// <summary>
/// A0 自检（0.2.0 层 1）：<see cref="ProcessMetrics.Sample"/> 必须取"此刻"的值。
///
/// 为什么需要它：0.1.5 里 <c>ProcessMetrics.Self</c> 是静态缓存的 <see cref="Process"/>，
/// <c>Sample()</c> 从不 <c>Refresh()</c> —— 同一时刻 status.json 报的私有内存只有真实值的 38%
/// （15.55 MB vs 40.4 MB），而这几项正是"内存有没有涨"的唯一判读口径。这个用例用
/// "先采样 → 分配 32 MB → 再采样"把"缓存旧值"这种实现钉死在失败侧，不需要真机。
/// </summary>
internal static class MetricsTests
{
    private const int ChunkBytes = 1024 * 1024;
    private const int ChunkCount = 32;

    public static int Run()
    {
        int failures = 0;

        ProcessMetrics before = ProcessMetrics.Sample();

        // 制造约 32 MB 私有增长；逐块 touch，避免分配被优化掉。
        var blocks = new byte[ChunkCount][];
        for (int i = 0; i < ChunkCount; i++)
        {
            blocks[i] = new byte[ChunkBytes];
            blocks[i][0] = 1;
            blocks[i][ChunkBytes - 1] = 2;
        }

        ProcessMetrics after = ProcessMetrics.Sample();
        long growth = after.PrivateBytes - before.PrivateBytes;

        Check(ref failures, growth > 16L * 1024 * 1024,
            $"采样要跟着分配走（实测增长 {growth / (1024 * 1024)} MB，应大于 16 MB）；" +
            "若停在 0 附近，说明进程句柄没有 Refresh，报的还是旧值");

        using (Process fresh = Process.GetCurrentProcess())
        {
            long real = fresh.PrivateMemorySize64;
            long diff = Math.Abs(real - after.PrivateBytes);
            Check(ref failures, diff < 1024 * 1024,
                $"同刻私有内存应与系统读数一致（status 报 {after.PrivateBytes / (1024 * 1024)} MB，" +
                $"系统读 {real / (1024 * 1024)} MB，差 {diff / 1024} KB，应小于 1 MB）");
        }

        Check(ref failures, after.GcHeapCommittedBytes > 0,
            "GC 已提交应大于 0（TotalCommittedBytes 尚未填上时必须回落到 HeapSizeBytes，不能报 0）");

        Check(ref failures, after.GcHeapLiveBytes > 0, "GC 活动堆应大于 0");
        Check(ref failures, after.ThreadCount > 0, "线程数应大于 0");

        GC.KeepAlive(blocks);

        Console.WriteLine(failures == 0 ? "METRICS: PASS" : $"METRICS: FAIL（{failures} 项）");
        return failures == 0 ? 0 : 1;
    }

    private static void Check(ref int failures, bool ok, string message)
    {
        Console.WriteLine((ok ? "[OK]   " : "[FAIL] ") + message);
        if (!ok) failures++;
    }
}
