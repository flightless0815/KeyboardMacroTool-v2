using System.Diagnostics;

namespace Kmt.Infrastructure.Diagnostics;

/// <summary>
/// 进程级内存与 GC 指标（只读采样；只缓存 Process 句柄，不缓存指标本身）。
///
/// 为什么单列一个类型（0.1.5）：2026-09-23 排查"内存开启时 10 MB、用一会儿慢慢涨"时，
/// 外部只能拿到工作集与私有提交，**拿不到"GC 堆里到底有多少"** —— 于是无法区分
///   · 分配 churn 导致的堆棘轮/碎片（会收敛，属正常），与
///   · 对象被真的持有（泄漏，不会收敛）；
/// 而当时唯一能回答这个问题的工具（dotnet-counters）在本机装不了（NuGet 源被禁用）。
/// 所以这几项指标做进 status.json 与 --report：它们是**判读口径的一部分**，不是临时调试输出。
///
/// 采集频率 = 状态文件写入频率（默认 5 秒），因此这里的少量分配（Process.Threads 会枚举线程）
/// 完全可以接受；热路径（按键回调）绝不会调用它。
/// </summary>
/// <param name="WorkingSetBytes">工作集（含共享程序集页，不能当作"本进程私有开销"）。</param>
/// <param name="PrivateBytes">私有提交（真正的本进程开销，判读增长主要看它）。</param>
/// <param name="GcHeapCommittedBytes">GC 堆已提交（含空闲段；长期上涨而活动平稳 = 棘轮/碎片）。</param>
/// <param name="GcHeapLiveBytes">GC 堆当前活动字节（长期上涨 = 可能有对象被持有）。</param>
/// <param name="LohBytes">大对象堆大小。</param>
public readonly record struct ProcessMetrics(
    long WorkingSetBytes,
    long PrivateBytes,
    long GcHeapCommittedBytes,
    long GcHeapLiveBytes,
    long LohBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    int ThreadCount)
{
    public static ProcessMetrics Sample()
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo();

        // GenerationInfo 四段依次是 Gen0 / Gen1 / Gen2 / LOH。
        long loh = info.GenerationInfo.Length > 3 ? info.GenerationInfo[3].SizeAfterBytes : 0;

        Process self = Self;
        int threads;
        try
        {
            threads = self.Threads.Count;
        }
        catch
        {
            threads = -1;   // 取不到就如实报 -1，不要假装是 0
        }

        return new ProcessMetrics(
            self.WorkingSet64,
            self.PrivateMemorySize64,
            // HeapSizeBytes 从第一刻起就有值；TotalCommittedBytes 要等**第一次 GC 之后**才被填上
            // （引擎启动后 50 秒都可能一次 Gen0 都没发生 —— 实测），拿它当"已提交"会长期显示 0。
            info.HeapSizeBytes,
            GC.GetTotalMemory(forceFullCollection: false),
            loh,
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            threads);
    }

    /// <summary>本进程句柄：只取一次，避免每 5 秒重新打开一个进程句柄。</summary>
    private static readonly Process Self = Process.GetCurrentProcess();
}
