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
/// <remarks>
/// 0.2.0（A0）：<see cref="Sample"/> 每次都会先 <c>Refresh()</c> 进程句柄 —— 0.1.5 不刷新，
/// 报出来的是句柄第一次读数（实测同一时刻私有内存只报真实值的 38%），而这几项又是
/// "内存有没有涨"的唯一判读口径，过期值比没有值更危险。
/// </remarks>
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

        // GenerationInfo 四段依次是 Gen0 / Gen1 / Gen2 / LOH。拿不到就报 -1（"未知"），
        // 而 0 是真实值（首次 GC 之前 LOH 里确实什么都没有）。
        long loh = info.GenerationInfo.Length > 3 ? info.GenerationInfo[3].SizeAfterBytes : -1;

        Process self = Self;

        // A0：**必须刷新**。自 0.1.5 起这个句柄是静态缓存的，不 Refresh 就永远返回
        // 第一次读到的值（实测同刻 private 报 15.55 MB 而系统读数 40.4 MB）。
        // 代价：每 5 秒一次计数刷新，与随后的线程枚举同一量级，可忽略。
        self.Refresh();

        int threads;

        // R6（0.2.0）：Process.Threads 每次都会枚举一遍线程，是空闲期分配的主因之一
        // （实测 gen0 预算很大，2.7 小时才回收 1 次，于是这点分配全攒在堆上）。
        // 线程数不可能是"判读关键"，降到 30 秒一档即可。
        long nowTicks = Environment.TickCount64;
        if (_threadsAtTicks == 0 || nowTicks - _threadsAtTicks >= ThreadSampleIntervalMs)
        {
            try
            {
                _threads = self.Threads.Count;
            }
            catch
            {
                _threads = -1;   // 取不到就如实报 -1，不要假装是 0
            }

            _threadsAtTicks = nowTicks;
        }

        threads = _threads;

        // TotalCommittedBytes 要等**第一次 GC 之后**才被填上；HeapSizeBytes 也是"上一次 GC 的快照"，
        // 于是进程刚起来、还没发生过任何 GC 时**两者都是 0**（0.2.0 实机验收第一手观测：
        // 启动 8 秒后 committed=0 而活动堆已经 3.3 MB）。
        // 这与 0.1.5 报告里"长期显示 0"是同一个坑，所以兜底再退一层：拿活动堆当"至少提交了这么多"。
        // **判读口径**：committed < live 就说明还没发生过 GC，此时以 gcHeapLiveBytes 为准。
        long committed = info.TotalCommittedBytes;
        if (committed <= 0) committed = info.HeapSizeBytes;
        long live = GC.GetTotalMemory(forceFullCollection: false);
        if (committed < live) committed = live;

        return new ProcessMetrics(
            self.WorkingSet64,
            self.PrivateMemorySize64,
            committed,
            live,
            loh,
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            threads);
    }

    /// <summary>本进程句柄：只取一次，避免每 5 秒重新打开一个进程句柄。</summary>
    private static readonly Process Self = Process.GetCurrentProcess();

    /// <summary>线程数采样间隔（R6）：30 秒一档。</summary>
    private const long ThreadSampleIntervalMs = 30_000;

    private static int _threads = -1;
    private static long _threadsAtTicks;
}
