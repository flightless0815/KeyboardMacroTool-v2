using System.Collections.Concurrent;
using System.Text;
using Kmt.Core.Diagnostics;

namespace Kmt.Infrastructure.Diagnostics;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error,
}

/// <summary>
/// 一次清理的结果（只读快照）。引擎把它灌进 status、界面据此显示"上次清理删了几个、释放多少"。
/// </summary>
public sealed record LogUsage(
    int Files,
    long Bytes,
    DateTimeOffset? LastCleanupAt,
    int LastDeleted,
    long LastFreed,
    int FailedDeletes);

/// <summary>
/// 滚动文件日志。写入方（含钩子线程）只入队，落盘由后台线程负责，
/// 因此"钩子线程绝不碰 IO"这条约定在实现上是被强制的。
/// 文件按天滚动：engine-yyyyMMdd.log，并按策略清理旧文件（按天 + 按占用，0.2.1）。
/// </summary>
public sealed class EngineLog : IDisposable
{
    private readonly ConcurrentQueue<LogEntry> _queue = new();
    private readonly string _directory;
    private readonly string _prefix;
    private int _retainDays;
    private long _maxBytes;

    /// <summary>
    /// 日志保留天数（0.2.0 S8；0.2.1 起允许 0 = 不按天数清理，且**立即生效**）。
    /// 0.1.5 把它在构造时硬编码成 14，UI 里改 <c>settings.logRetainDays</c> 提示"需重启生效"、却永远不生效。
    /// </summary>
    public int RetainDays
    {
        get => Volatile.Read(ref _retainDays);
        set => Volatile.Write(ref _retainDays, LogCleanupPolicy.ClampRetainDays(value));
    }

    /// <summary>日志占用上限（字节，0 = 不按占用清理）。0.2.1 新增：与保留天数并存，任一超限即清理。</summary>
    public long MaxBytes
    {
        get => Interlocked.Read(ref _maxBytes);
        set => Interlocked.Exchange(ref _maxBytes,
            Math.Clamp(value, 0, LogCleanupPolicy.ToBytes(LogCleanupPolicy.MaxMaxMB)));
    }

    /// <summary>当前策略（按天 + 按占用）。</summary>
    public LogCleanupPolicy Policy => new(RetainDays, MaxBytes);

    private LogUsage _usage = new(0, 0, null, 0, 0, 0);

    /// <summary>最近一次清理的结果与本前缀当前的占用。</summary>
    public LogUsage Usage => Volatile.Read(ref _usage);

    private readonly object _cleanupGate = new();

    /// <summary>"当天文件自己就超上限"这条 WARN 每天最多一条（否则 30 秒一次会刷屏）。</summary>
    private DateOnly _capWarnDate = DateOnly.MinValue;

    private readonly Thread _worker;
    private readonly ManualResetEventSlim _signal = new(false);
    private readonly CancellationTokenSource _stop = new();
    private readonly bool _mirrorToConsole;

    private StreamWriter? _writer;
    private DateOnly _writerDate;
    private int _dropped;

    /// <summary>
    /// 队列估算内存的硬上限（0.1.5）：**4 MB 预算**，留出余量让"任何时刻 ≤ 5 MB"这条判据成立。
    /// 每条按 <c>line.Length × 2</c>（UTF-16）+ <see cref="PerLineOverheadBytes"/> 估算。
    /// </summary>
    private const long QueueByteBudget = 4L * 1024 * 1024;

    /// <summary>每行除字符本身之外的固定开销估算（字符串对象头 + 队列槽位引用）。</summary>
    private const int PerLineOverheadBytes = 24;

    /// <summary>当前排队行的估算总字节数（入队加、出队减）。</summary>
    private long _queuedBytes;

    public EngineLog(string directory, string prefix = "engine",
        int retainDays = LogCleanupPolicy.DefaultRetainDays, bool mirrorToConsole = false,
        int maxMB = LogCleanupPolicy.DefaultMaxMB)
    {
        _directory = directory;
        _prefix = prefix;
        _retainDays = LogCleanupPolicy.ClampRetainDays(retainDays);
        _maxBytes = LogCleanupPolicy.ToBytes(maxMB);
        _mirrorToConsole = mirrorToConsole;

        Directory.CreateDirectory(directory);
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "kmt-log",
        };
        _worker.Start();
    }

    public string DirectoryPath => _directory;

    public string CurrentFilePath => Path.Combine(_directory, $"{_prefix}-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>被丢弃的行数（队列超出内存预算 / 写入失败）。</summary>
    public int DroppedMessages => Volatile.Read(ref _dropped);

    /// <summary>
    /// 队列当前的估算占用（字节）。"日志风暴把内存吃掉"这件事靠它可判读：正常运行时是几千字节。
    /// </summary>
    public long QueuedBytes => Interlocked.Read(ref _queuedBytes);

    public void Debug(string message) => Write(LogLevel.Debug, "debug", message);

    public void Info(string message) => Write(LogLevel.Info, "info", message);

    public void Warn(string message) => Write(LogLevel.Warn, "warn", message);

    public void Error(string message) => Write(LogLevel.Error, "error", message);

    public void Error(string message, Exception exception) =>
        Write(LogLevel.Error, "error", message + " | " + exception.GetType().Name + ": " + exception.Message);

    /// <summary>写入一条带分类的事件行，便于事后用 grep 统计。</summary>
    public void Event(string category, string message) => Write(LogLevel.Info, category, message);

    private void Write(LogLevel level, string category, string message)
    {
        if (level == LogLevel.Debug && !_mirrorToConsole) { /* 仍然记录，Debug 只在需要时打开 */ }

        string line = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level.ToString().ToUpperInvariant()}] [{category}] {message}");

        // 队列内存硬上限（0.1.5）：超预算就丢这一行并计数 —— **绝不阻塞调用方**
        // （钩子线程也会写日志），也绝不让队列无界增长。
        // 改造前这里只 `if (_queue.Count > 20_000) _dropped++`：只计数、照样入队，等于没有上界。
        int estimate = EstimateBytes(line);
        if (Interlocked.Read(ref _queuedBytes) + estimate > QueueByteBudget)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        // R5（0.2.0）：估算字节只算一次并随行走（原来入队算一次、出队又算一次，同一行两遍）。
        _queue.Enqueue(new LogEntry(line, estimate));
        Interlocked.Add(ref _queuedBytes, estimate);
        if (_mirrorToConsole) Console.WriteLine(line);
        _signal.Set();
    }

    /// <summary>队列条目：行文本 + 入队时算好的估算字节（R5）。</summary>
    private readonly record struct LogEntry(string Line, int Bytes);

    /// <summary>一行日志的估算内存（字符本身 + 固定开销）。入队与出队用同一个口径，账才对得上。</summary>
    private static int EstimateBytes(string line) => line.Length * 2 + PerLineOverheadBytes;

    private void WorkerLoop()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        bool firstRound = true;
        while (!_stop.IsCancellationRequested)
        {
            // R4（0.2.0）：先 Reset 再排空，然后把等待改成无限 —— 排空期间到达的行会 Set 信号，
            // 下一次 Wait 立即返回（粘性信号），因此不会漏唤醒；空闲时也不再每 250 毫秒醒一次。
            _signal.Reset();
            Drain();

            if (_stop.IsCancellationRequested) break;

            // 启动先清一次（0.2.1）：否则"改了阈值却要等到下一次写入 + 30 秒"才动，
            // 而用户刚开程序时正是最想看到结果的时候。
            if (firstRound || stopwatch.ElapsedMilliseconds > 30_000)
            {
                firstRound = false;
                stopwatch.Restart();
                Cleanup();
            }

            _signal.Wait();
        }

        Drain();
        CloseWriter();
    }

    private void Drain()
    {
        if (_queue.IsEmpty) return;

        int lostLines = 0;
        try
        {
            EnsureWriter();

            // R5（0.2.0）：复用同一个 StringBuilder（原来每批 new 一个），并且每批只 Flush 一次。
            _builder.Clear();
            int linesThisBatch = 0;
            while (_queue.TryDequeue(out LogEntry entry))
            {
                Interlocked.Add(ref _queuedBytes, -entry.Bytes);
                _builder.AppendLine(entry.Line);
                lostLines++;
                linesThisBatch++;
                if (_builder.Length > 64 * 1024) break;
            }

            if (linesThisBatch > 0)
            {
                _writer?.Write(_builder.ToString());
                _writer?.Flush();
            }

            lostLines = 0;   // 写成功了，这批不算丢
        }
        catch (Exception ex)
        {
            // S8：丢了几行就记几行。0.1.5 不论整批多大都只加 1 个丢弃计数，
            // 于是"日志丢了多少"这个判据本身就是假的。
            Interlocked.Add(ref _dropped, Math.Max(1, lostLines));
            Console.Error.WriteLine("日志写入失败: " + ex.Message);
        }
    }

    private readonly StringBuilder _builder = new(64 * 1024);

    private void EnsureWriter()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_writer is not null && _writerDate == today) return;

        CloseWriter();
        string path = Path.Combine(_directory, $"{_prefix}-{today:yyyyMMdd}.log");
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), Encoding.UTF8)
        {
            AutoFlush = false,
        };
        _writerDate = today;
    }

    private void CloseWriter()
    {
        try
        {
            _writer?.Flush();
            _writer?.Dispose();
        }
        catch
        {
            // 关闭失败不应影响退出流程
        }
        finally
        {
            _writer = null;
        }
    }

    /// <summary>
    /// 按策略清一次（0.2.1）：按天 + 按占用，两条都实现、同时生效，0 = 关掉该条。
    ///
    /// 判定本身在 <see cref="LogCleanupPlanner"/>（纯函数、可单测）；这里只做枚举、删除与记账。
    /// **当天那份文件永不被删** —— 它正在被追加写，删了只会让日志当天从头再来、还可能在句柄上踩雷。
    /// 单文件删除失败（被占用 / 无权限）只跳过并计数，不中断整轮（旧实现一处失败就终止后面全部）。
    /// </summary>
    public LogUsage Cleanup()
    {
        lock (_cleanupGate)
        {
            DateTime now = DateTime.Now;
            LogCleanupPolicy policy = Policy;

            List<LogFileInfo> files;
            try
            {
                files = EnumerateFiles(now);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("枚举日志文件失败: " + ex.Message);
                return _usage;
            }

            LogCleanupPlan plan = LogCleanupPlanner.Plan(files, policy, now);
            int deleted = 0;
            int failed = 0;
            long freed = 0;

            foreach (LogFileInfo file in plan.Deletions)
            {
                try
                {
                    File.Delete(file.FullPath);
                    deleted++;
                    freed += Math.Max(0, file.Length);
                }
                catch (Exception)
                {
                    failed++;
                }
            }

            int filesLeft = Math.Max(0, plan.FileCount - deleted);
            long bytesLeft = Math.Max(0, plan.TotalBytes - freed);
            var usage = new LogUsage(filesLeft, bytesLeft, DateTimeOffset.Now, deleted, freed, failed);
            Volatile.Write(ref _usage, usage);

            if (deleted > 0)
            {
                Event("LOG_CLEANUP",
                    $"清理旧日志：删除 {deleted} 个文件，释放 {LogCleanupPlanner.FormatBytes(freed)}" +
                    $"（策略：{policy.Describe()}；剩余 {filesLeft} 个 / {LogCleanupPlanner.FormatBytes(bytesLeft)}）");
            }

            if (failed > 0)
            {
                Warn($"清理旧日志：{failed} 个文件删不掉（被占用或无权限），已跳过（策略：{policy.Describe()}）");
            }

            if (policy.CleansBySize && bytesLeft > policy.MaxBytes)
            {
                var today = DateOnly.FromDateTime(now);
                if (_capWarnDate != today)
                {
                    _capWarnDate = today;
                    Warn($"日志占用 {LogCleanupPlanner.FormatBytes(bytesLeft)} 仍超过上限 " +
                         $"{LogCleanupPlanner.FormatBytes(policy.MaxBytes)}：当天的文件不能删（正在写），明天滚动后自动清理");
                }
            }

            return usage;
        }
    }

    /// <summary>
    /// 应用新策略并**立刻**清一次（配置重载时用）。返回值即清理结果，调用方可以写日志/刷状态。
    /// </summary>
    public LogUsage ApplyPolicy(int retainDays, int maxMB)
    {
        RetainDays = retainDays;
        MaxBytes = LogCleanupPolicy.ToBytes(maxMB);
        return Cleanup();
    }

    private List<LogFileInfo> EnumerateFiles(DateTime now)
    {
        var list = new List<LogFileInfo>();
        var today = DateOnly.FromDateTime(now);

        foreach (string path in Directory.EnumerateFiles(_directory, _prefix + "-*.log"))
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;

                // "当天"按**文件名里的日期**判断（滚动是按天切文件，名字才是权威）；
                // 名字不符合约定时退化成"最后写入时间是不是今天" —— 宁可少删，不可误删正在写的。
                // 另外：写句柄当前挂在哪个文件上，那个文件永远算当天（跨午夜时它可能叫昨天）。
                bool isToday = LogCleanupPlanner.TryParseDate(info.Name, _prefix, out DateOnly date)
                    ? date == today
                    : DateOnly.FromDateTime(info.LastWriteTime) == today;

                if (!isToday && _writer is not null &&
                    LogCleanupPlanner.TryParseDate(info.Name, _prefix, out DateOnly writerDate) &&
                    writerDate == _writerDate)
                {
                    isToday = true;
                }

                list.Add(new LogFileInfo(info.FullName, info.LastWriteTime, info.Length, isToday));
            }
            catch (Exception)
            {
                // 单个文件读不到元数据就跳过，不因为它影响整轮清理
            }
        }

        return list;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _signal.Set();
        if (!_worker.Join(TimeSpan.FromSeconds(3)))
        {
            // 后台线程来不及收尾就放弃，避免阻塞退出
        }
        _signal.Dispose();
        _stop.Dispose();
    }
}
