using System.Collections.Concurrent;
using System.Text;

namespace Kmt.Infrastructure.Diagnostics;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error,
}

/// <summary>
/// 滚动文件日志。写入方（含钩子线程）只入队，落盘由后台线程负责，
/// 因此"钩子线程绝不碰 IO"这条约定在实现上是被强制的。
/// 文件按天滚动：engine-yyyyMMdd.log，并清理超过保留期的旧文件。
/// </summary>
public sealed class EngineLog : IDisposable
{
    private readonly ConcurrentQueue<LogEntry> _queue = new();
    private readonly string _directory;
    private readonly string _prefix;
    private int _retainDays;

    /// <summary>
    /// 日志保留天数（0.2.0 S8）。0.1.5 把它在构造时硬编码成 14，UI 里改 <c>settings.logRetainDays</c>
    /// 提示"需重启生效"、却永远不生效。现在配置加载完成后会把它写回来，下次清理即按新值执行。
    /// </summary>
    public int RetainDays
    {
        get => Volatile.Read(ref _retainDays);
        set => Volatile.Write(ref _retainDays, Math.Clamp(value, 1, 3650));
    }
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

    public EngineLog(string directory, string prefix = "engine", int retainDays = 14, bool mirrorToConsole = false)
    {
        _directory = directory;
        _prefix = prefix;
        _retainDays = retainDays;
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
        while (!_stop.IsCancellationRequested)
        {
            // R4（0.2.0）：先 Reset 再排空，然后把等待改成无限 —— 排空期间到达的行会 Set 信号，
            // 下一次 Wait 立即返回（粘性信号），因此不会漏唤醒；空闲时也不再每 250 毫秒醒一次。
            _signal.Reset();
            Drain();

            if (_stop.IsCancellationRequested) break;

            if (stopwatch.ElapsedMilliseconds > 30_000)
            {
                stopwatch.Restart();
                CleanupOldFiles();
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

    private void CleanupOldFiles()
    {
        try
        {
            var cutoff = DateTime.Now.Date.AddDays(-_retainDays);
            foreach (string file in Directory.EnumerateFiles(_directory, _prefix + "-*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
            }
        }
        catch
        {
            // 清理失败不影响运行
        }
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
