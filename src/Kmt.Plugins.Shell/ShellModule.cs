using System.Diagnostics;
using System.Text;
using Kmt.Contracts.Actions;

namespace Kmt.Plugins.Shell;

/// <summary>
/// `powershell` 动作（M3b 第三片）：把一段脚本交给后台的 <c>powershell.exe</c> 执行，
/// 并把脚本、stdout、stderr、退出码或超时写进配置目录下的 <c>powershell_last.log</c>。
///
/// 与 v1 的差别只有一处（而且是为了不让它被误判）：v1 自己等 30 秒；这里**按参数声明超时预算**
/// （`timeoutMs`，默认 30000），由宿主按 <c>max(全局超时, 声明值)</c> 执行这一次，
/// 并且这一类超时不计入插件熔断（脚本慢不是插件故障）。
/// </summary>
public sealed class ShellModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version;

    public string Id => "shell";

    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[] { new PowerShellAction() };
}

internal sealed class PowerShellAction : IMacroAction, IActionTimeoutBudget
{
    /// <summary>配置里存的动作 id（v1 老配置就是这个，改不得）。</summary>
    public const string ActionId = "powershell";

    /// <summary>日志文件名（v1 同名，界面与文档都指向它）。</summary>
    public const string LogFileName = "powershell_last.log";

    private const int DefaultTimeoutMs = 30_000;
    private const int MinTimeoutMs = 1_000;
    private const int MaxTimeoutMs = 600_000;

    public ActionDescriptor Describe() => new(
        ActionId,
        "执行 PowerShell",
        "在后台执行一段 PowerShell 脚本（隐藏窗口）。脚本、stdout、stderr、退出码或超时都会写进配置目录下的 powershell_last.log。",
        AllowTryRun: false,          // 它会真的执行任意脚本，绝不能算"试"
        new[]
        {
            new ActionFieldDescriptor("script", "脚本", ActionFieldType.MultilineText,
                Required: true,
                Group: "脚本",
                Hint: "就是交给 powershell.exe 的那段命令。要输出请用 Write-Output；执行记录见配置目录下的 " + LogFileName),

            new ActionFieldDescriptor("timeoutMs", "超时（毫秒）", ActionFieldType.Integer,
                DefaultValue: ActionJson.Of(DefaultTimeoutMs),
                Group: "脚本",
                Hint: "脚本最长跑多久（默认 30 秒）。超时会杀掉进程并在日志里写明 timeout；这一类超时不会把插件熔断。",
                Min: MinTimeoutMs,
                Max: MaxTimeoutMs),
        });

    public ActionValidation Validate(ActionParameters parameters) =>
        string.IsNullOrWhiteSpace(parameters.GetString("script"))
            ? ActionValidation.Invalid("脚本不能为空")
            : ActionValidation.Valid;

    /// <summary>没有历史字段要归并：v1→v4 的迁移已经把脚本正文落成 `script`（有单测钉住）。</summary>
    public ActionParameters? Normalize(ActionParameters parameters) => null;

    /// <summary>这次执行需要多少毫秒（宿主取 max(全局, 这里)）。</summary>
    public int TimeoutMs(ActionParameters parameters)
    {
        int declared = parameters.GetInt("timeoutMs", DefaultTimeoutMs);
        if (declared <= 0) return DefaultTimeoutMs;

        return Math.Clamp(declared, MinTimeoutMs, MaxTimeoutMs);
    }

    public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
    {
        string script = parameters.GetString("script");
        int budgetMs = TimeoutMs(parameters);
        string? logPath = LogPathOf(context);

        DateTimeOffset startedAt = DateTimeOffset.Now;
        string stdout = "";
        string stderr = "";
        string exitCodeText = "timeout";
        string state = "启动失败";
        string exePath = ResolvePowerShellPath();

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + Encode(script),
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };

            process.Start();

            // 两个流都要**同时**读：只读一个、另一个写满管道会互相死等。
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            // 不在这里自己计时：超时由宿主的执行器统一管（它会取消这个 token），
            // 这里只在取消时把子进程杀掉 —— 否则脚本会继续在后台跑。
            using (cancellationToken.Register(() => TryKill(process)))
            {
                try
                {
                    process.WaitForExit();
                }
                catch (Exception)
                {
                    // 进程已经被杀：下面的 IsCancellationRequested 会把它记成 timeout。
                }
            }

            bool exited = process.HasExited;
            DrainOutput(stdoutTask, out stdout);
            DrainOutput(stderrTask, out stderr);

            if (cancellationToken.IsCancellationRequested)
            {
                state = "超时，进程已终止";
            }
            else if (exited)
            {
                exitCodeText = process.ExitCode.ToString();
                state = "已结束";
            }
        }
        catch (Exception ex)
        {
            // 起不了进程（找不到可执行文件、权限被拒……）：**如实**记成"启动失败"。
            // 这里曾经会写成 "timeout"（因为退出码初值是 timeout）—— 那会把"根本没能启动"
            // 误导成"脚本太慢"，实测就是这么被误读的。
            stderr = stderr.Length > 0 ? stderr + Environment.NewLine + ex.Message : ex.Message;
            exitCodeText = "start-failed";
            state = "启动失败";
        }

        WriteLog(logPath, startedAt, exePath, budgetMs, script, state, exitCodeText, stdout, stderr);

        context.Log(state switch
        {
            "已结束" => $"PowerShell 已结束：退出码 {exitCodeText}（日志：{logPath ?? "（未写：没有配置目录）"}）",
            "超时，进程已终止" => $"PowerShell 超出声明的 {budgetMs} 毫秒预算，已终止（日志：{logPath ?? "（未写：没有配置目录）"}）",
            _ => $"PowerShell 无法启动：{FirstLine(stderr)}（日志：{logPath ?? "（未写：没有配置目录）"}）",
        });

        return Task.CompletedTask;
    }

    private static string FirstLine(string text)
    {
        int index = text.IndexOfAny(new[] { '\r', '\n' });
        return index <= 0 ? text : text[..index];
    }

    /// <summary>
    /// 找 `powershell.exe`：**先用绝对路径**（`%SystemDirectory%\WindowsPowerShell\v1.0\powershell.exe`），
    /// 找不到再退回按名字交给系统去 PATH 里找。
    ///
    /// 为什么不能只写名字（实测缺陷）：插件原先直接 `Process.Start("powershell.exe")`，而引擎那个进程
    /// 的环境里没解析到它（Win32 错误就是"系统找不到指定的文件"），于是这个动作**永远启动失败**。
    /// 这台机器的 PATH 有两万多字符，靠 PATH 解析本来就脆；用 `Environment.SystemDirectory`
    /// 还自带位数适配（32 位宿主下就是 SysWOW64），所以绝对路径是更稳的第一选择。
    /// </summary>
    internal static string ResolvePowerShellPath()
    {
        if (!string.IsNullOrEmpty(Environment.SystemDirectory))
        {
            string direct = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(direct)) return direct;

            string windows = Path.GetDirectoryName(Environment.SystemDirectory.TrimEnd(Path.DirectorySeparatorChar)) ?? "";
            if (windows.Length > 0)
            {
                string fromWindows = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
                if (File.Exists(fromWindows)) return fromWindows;
            }
        }

        return "powershell.exe";   // 最后退回按名字找（PATH 里能找到就行）
    }

    /// <summary>把已经开始的读取任务收回来（进程结束/被杀之后它们会立刻完成）。</summary>
    private static void DrainOutput(Task<string> task, out string text)
    {
        try
        {
            text = task.Wait(TimeSpan.FromSeconds(2)) ? task.Result : "";
        }
        catch (Exception)
        {
            text = "";
        }
    }

    private static string? LogPathOf(IActionContext context)
    {
        string directory = context.DataDirectory;
        if (string.IsNullOrWhiteSpace(directory)) return null;

        try
        {
            Directory.CreateDirectory(directory);
            return Path.Combine(directory, LogFileName);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WriteLog(string? logPath, DateTimeOffset startedAt, string exePath, int budgetMs,
        string script, string state, string exitCodeText, string stdout, string stderr)
    {
        if (logPath is null) return;

        var text = new StringBuilder();
        text.AppendLine("Started : " + startedAt.ToString("yyyy-MM-dd HH:mm:ss zzz"));
        text.AppendLine("Exe     : " + exePath);
        text.AppendLine("Result  : " + state);
        text.AppendLine("ExitCode: " + exitCodeText);
        text.AppendLine("Timeout : " + budgetMs + " 毫秒（本动作声明的预算；宿主按 max(全局超时, 这个值) 执行）");
        text.AppendLine("Script  :");
        text.AppendLine(script);
        text.AppendLine("STDOUT  :");
        text.AppendLine(stdout);
        text.AppendLine("STDERR  :");
        text.AppendLine(stderr);

        try
        {
            File.WriteAllText(logPath, text.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception)
        {
            // 写不了日志不影响脚本已经执行完这个事实；引擎日志里那条 context.Log 仍然在。
        }
    }

    /// <summary>`-EncodedCommand` 要的是 UTF-16LE 的 Base64（这样脚本里的中文与引号都不必转义）。</summary>
    private static string Encode(string script) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // 进程可能刚好自己结束了；杀不掉不是错误。
        }
    }
}
