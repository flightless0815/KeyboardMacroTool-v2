using System.Text;

namespace Kmt.App;

/// <summary>
/// 界面自己的日志。
///
/// 为什么界面也要写日志：界面出问题时（连不上、保存被拒、刷新卡住）用户能给的只有一句"没反应"，
/// 而这些东西**恰恰不在引擎日志里**（引擎那边看到的是"没人连我"）。日志落在引擎同一个 logs 目录下，
/// 排查时两边的时间线能直接对上。写不进去（权限）就退回临时目录，绝不因为日志失败而影响界面。
/// </summary>
internal static class AppLog
{
    private static readonly object Gate = new();
    private static string? _path;
    private static bool _disabled;

    public static string? Path { get; private set; }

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
            _path = System.IO.Path.Combine(directory, $"app-{DateTime.Now:yyyyMMdd}.log");
            Path = _path;
            Info($"界面启动（进程 {Environment.ProcessId}，日志 {_path}）");
        }
        catch
        {
            _disabled = true;
        }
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
        }
    }
}
