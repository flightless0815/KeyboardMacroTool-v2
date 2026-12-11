using System.Text;
using Kmt.Core.Config;
using Kmt.Core.Diagnostics;

namespace Kmt.App;

/// <summary>界面自己那份日志的占用与上次清理结果（只读快照，喂「高级 / 诊断」那行）。</summary>
internal sealed record AppLogUsage(
    int Files,
    long Bytes,
    DateTimeOffset? LastCleanupAt,
    int LastDeleted,
    long LastFreed,
    int FailedDeletes);

/// <summary>
/// 界面自己的日志。
///
/// 为什么界面也要写日志：界面出问题时（连不上、保存被拒、刷新卡住）用户能给的只有一句"没反应"，
/// 而这些东西**恰恰不在引擎日志里**（引擎那边看到的是"没人连我"）。日志落在引擎同一个 logs 目录下，
/// 排查时两边的时间线能直接对上。写不进去（权限）就退回临时目录，绝不因为日志失败而影响界面。
///
/// 清理（0.2.1）：
///  · 界面的 app-*.log 与引擎的 engine-*.log **各清各的**（各扫自己前缀，互不删对方文件）；
///  · 策略与引擎同一套（<see cref="LogCleanupPolicy"/>：按天数 + 按占用，0 = 关掉该条）；
///  · 策略从 engine.json 的 settings 段**只读**一次拿到（引擎没跑时也照用户的设置清），
///    运行中在界面里改设置则从草稿即时生效；
///  · 启动先清一次，之后写日志触发 + 30 秒节流；清理本身跑在线程池上，不占界面线程。
/// </summary>
internal static class AppLog
{
    private static readonly object Gate = new();
    private static string? _path;
    private static string? _directory;
    private static bool _disabled;
    private static LogCleanupPolicy _policy = LogCleanupPolicy.Default;
    private static AppLogUsage _usage = new(0, 0, null, 0, 0, 0);

    /// <summary>两次清理之间的最小间隔（毫秒）：写一条日志就扫一遍目录太浪费。</summary>
    private const long CleanupIntervalMs = 30_000;

    private static long _lastCleanupTicks = Environment.TickCount64 - CleanupIntervalMs;
    private static int _cleanupQueued;
    private static DateOnly _capWarnDate = DateOnly.MinValue;

    public static string? Path { get; private set; }

    /// <summary>日志目录（界面那行占用提示与「打开日志目录」共用）。</summary>
    public static string? DirectoryPath => _directory;

    /// <summary>当前策略。</summary>
    public static LogCleanupPolicy Policy => _policy;

    /// <summary>最近一次清理的结果与当前占用。</summary>
    public static AppLogUsage Usage => Volatile.Read(ref _usage);

    /// <summary>在界面启动时调用一次。<paramref name="configDirectory"/> 为空时用引擎的默认配置目录。</summary>
    public static void Init(string? configDirectory)
    {
        try
        {
            // 没给 --config-dir 时**不能**落到临时目录：引擎默认用 %ProgramData%\KeyboardMacroTool，
            // 而 README 也让使用者去那儿找 app-*.log —— 两边不一致的后果是排障时找不到界面日志
            // （实测踩过：界面日志躲在 %TEMP%\Kmt.App 里，事故现场只剩引擎那一半）。
            string directory = !string.IsNullOrWhiteSpace(configDirectory)
                ? System.IO.Path.Combine(configDirectory, "logs")
                : System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "KeyboardMacroTool",
                    "logs");

            Directory.CreateDirectory(directory);
            _directory = directory;
            _path = System.IO.Path.Combine(directory, $"app-{DateTime.Now:yyyyMMdd}.log");
            Path = _path;

            _policy = ReadPolicy(configDirectory);

            Info($"界面启动（进程 {Environment.ProcessId}，日志 {_path}，清理策略 {_policy.Describe()}）");

            // 启动就先清一次：用户刚打开界面时最想看到的正是"日志到底占多少、有没有被清"。
            RequestCleanup(force: true);
        }
        catch
        {
            _disabled = true;
        }
    }

    /// <summary>
    /// 应用新策略并立刻清一次（界面里改了「保留天数 / 占用上限」时调用）。
    /// 只影响界面自己那份 app-*.log；引擎那份由引擎在它自己那边应用。
    /// </summary>
    public static void ApplyPolicy(LogCleanupPolicy policy)
    {
        if (policy == _policy) return;
        _policy = policy;
        RequestCleanup(force: true);
    }

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message) => Write("WARN", message, null);

    public static void Error(string message, Exception? error = null) => Write("ERROR", message, error);

    private static void Write(string level, string message, Exception? error)
    {
        if (_disabled) return;

        try
        {
            var builder = new StringBuilder()
                .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                .Append(" [").Append(level).Append("] ").Append(message);

            if (error is not null) builder.Append("：").Append(error.GetType().Name).Append(' ').Append(error.Message);

            lock (Gate)
            {
                if (_path is null) return;
                File.AppendAllText(_path, builder.AppendLine().ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            _disabled = true;   // 日志失败不该反复产生异常
            return;
        }

        RequestCleanup(force: false);
    }

    /// <summary>排一次清理（线程池）。带节流，且同一时刻只排一个。</summary>
    private static void RequestCleanup(bool force)
    {
        if (_disabled || _directory is null) return;

        if (!force)
        {
            long since = Environment.TickCount64 - Interlocked.Read(ref _lastCleanupTicks);
            if (since < CleanupIntervalMs) return;
        }

        if (Interlocked.Exchange(ref _cleanupQueued, 1) == 1) return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Interlocked.Exchange(ref _cleanupQueued, 0);
            RunCleanup();
        });
    }

    private static void RunCleanup()
    {
        string? directory = _directory;
        if (directory is null) return;

        Interlocked.Exchange(ref _lastCleanupTicks, Environment.TickCount64);

        try
        {
            DateTime now = DateTime.Now;
            LogCleanupPolicy policy = _policy;
            List<LogFileInfo> files = Enumerate(directory, now);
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
                catch
                {
                    failed++;
                }
            }

            int filesLeft = Math.Max(0, plan.FileCount - deleted);
            long bytesLeft = Math.Max(0, plan.TotalBytes - freed);
            Volatile.Write(ref _usage, new AppLogUsage(filesLeft, bytesLeft, DateTimeOffset.Now, deleted, freed, failed));

            if (deleted > 0)
            {
                Info($"清理界面日志：删除 {deleted} 个文件，释放 {LogCleanupPlanner.FormatBytes(freed)}" +
                     $"（策略：{policy.Describe()}；剩余 {filesLeft} 个 / {LogCleanupPlanner.FormatBytes(bytesLeft)}）");
            }

            if (failed > 0)
            {
                Warn($"清理界面日志：{failed} 个文件删不掉（被占用或无权限），已跳过");
            }

            if (policy.CleansBySize && bytesLeft > policy.MaxBytes)
            {
                var today = DateOnly.FromDateTime(now);
                if (_capWarnDate != today)
                {
                    _capWarnDate = today;
                    Warn($"界面日志占用 {LogCleanupPlanner.FormatBytes(bytesLeft)} 仍超过上限 " +
                         $"{LogCleanupPlanner.FormatBytes(policy.MaxBytes)}：当天的文件不能删（正在写），明天滚动后自动清理");
                }
            }
        }
        catch
        {
            // 清理失败不影响界面
        }
    }

    private static List<LogFileInfo> Enumerate(string directory, DateTime now)
    {
        var list = new List<LogFileInfo>();
        var today = DateOnly.FromDateTime(now);
        string? current = _path;

        foreach (string path in Directory.EnumerateFiles(directory, "app-*.log"))
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;

                // "当天"按文件名日期判断；**当前这份日志文件永远算当天**（跨午夜时它可能就叫昨天，
                // 但它还在被追加写 —— 删了等于当天日志从中间断掉）。
                bool isToday = string.Equals(info.FullName, current, StringComparison.OrdinalIgnoreCase) ||
                               (LogCleanupPlanner.TryParseDate(info.Name, "app", out DateOnly date)
                                   ? date == today
                                   : DateOnly.FromDateTime(info.LastWriteTime) == today);

                list.Add(new LogFileInfo(info.FullName, info.LastWriteTime, info.Length, isToday));
            }
            catch
            {
                // 单个文件读不到元数据就跳过
            }
        }

        return list;
    }

    /// <summary>
    /// 从 engine.json 的 settings 段读清理策略（**只读**，界面不写、不持有配置权威）。
    /// 文件缺失/损坏/字段非法一律落回默认值 —— 界面绝不能因为读不到配置而放弃写日志。
    /// </summary>
    private static LogCleanupPolicy ReadPolicy(string? configDirectory)
    {
        try
        {
            string directory = !string.IsNullOrWhiteSpace(configDirectory)
                ? configDirectory
                : System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "KeyboardMacroTool");

            string file = System.IO.Path.Combine(directory, PresetIndexDocument.FileName);
            if (!File.Exists(file)) return LogCleanupPolicy.Default;

            string json = File.ReadAllText(file, Encoding.UTF8);
            if (!PresetFileLayout.TryReadSettings(json, out SettingsEntry settings)) return LogCleanupPolicy.Default;

            return LogCleanupPolicy.FromSettings(settings.LogRetainDays, settings.LogMaxMB);
        }
        catch
        {
            return LogCleanupPolicy.Default;
        }
    }
}
