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
///
/// 0.1.5.2 的两处改动：
///   · 子进程改由宿主的 <see cref="IActionContext.StartChildProcess"/> 启动 —— 引擎提权时脚本默认
///     **降回普通权限**执行（0.1.5.1 是连坐管理员，实测被退版）；要管理员就在参数里勾「以管理员身份执行」。
///   · 脚本从 <c>-EncodedCommand</c> 改成临时 <c>.ps1</c> + <c>-File</c>：降权启动走 CreateProcessWithTokenW，
///     命令行上限 1024 字符，Base64 过的脚本很容易超。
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

            new ActionFieldDescriptor("elevate", "以管理员身份执行", ActionFieldType.Boolean,
                DefaultValue: ActionJson.Of(false),
                Group: "脚本",
                Hint: "不勾则跟随引擎：引擎是普通权限就是普通权限；引擎是提权运行的，从 0.1.5.2 起脚本会被**降回普通权限**执行。" +
                      "勾上则以管理员身份执行：引擎已提权时不弹 UAC（但提权会话的输出不回传），引擎没提权时走 runas 会弹一次 UAC。"),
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
        bool elevate = parameters.GetBool("elevate");
        int budgetMs = TimeoutMs(parameters);
        string? logPath = LogPathOf(context);

        DateTimeOffset startedAt = DateTimeOffset.Now;
        string stdout = "";
        string stderr = "";
        string exitCodeText = "timeout";
        string state = "启动失败";
        string privilege = "";
        string exePath = ResolvePowerShellPath();
        string? scriptFile = null;

        try
        {
            // 脚本体落成临时 .ps1、命令行只传路径 —— 不是为了好看：
            // 降权启动走 CreateProcessWithTokenW，官方文档写明命令行上限 1024 字符，
            // 而 -EncodedCommand 会把脚本 Base64 成两倍多长，脚本稍长就直接撞上限。
            // （顺带的好处：脚本里的中文由文件的 BOM 决定编码，不必再经过 Base64。）
            scriptFile = WriteScriptFile(script);

            var spec = new ChildProcessSpec(exePath, BuildArguments(scriptFile))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                Elevate = elevate,
            };

            // 权限由宿主定：引擎提权时这里默认把脚本降回普通权限（0.1.5.2）。
            using IChildProcessHandle child = context.StartChildProcess(spec);
            privilege = child.Privilege;

            // 两个流都要**同时**读：只读一个、另一个写满管道会互相死等。
            Task<string>? stdoutTask = child.StandardOutput?.ReadToEndAsync();
            Task<string>? stderrTask = child.StandardError?.ReadToEndAsync();

            // 不在这里自己计时：超时由宿主的执行器统一管（它会取消这个 token），
            // 这里只在取消时把子进程杀掉 —— 否则脚本会继续在后台跑。
            using (cancellationToken.Register(child.Kill))
            {
                try
                {
                    child.WaitForExit();
                }
                catch (Exception)
                {
                    // 进程已经被杀：下面的 IsCancellationRequested 会把它记成 timeout。
                }
            }

            bool exited = child.HasExited;
            stdout = AwaitText(stdoutTask);
            stderr = AwaitText(stderrTask);

            // runas（引擎没提权却要求管理员）那条路拿不到管道 —— 如实写"没回传"，
            // 而不是留一片空白让人以为脚本没有输出。
            if (child.StandardOutput is null) stdout = "（未捕获：以管理员身份执行的会话不回传输出）";

            if (cancellationToken.IsCancellationRequested)
            {
                state = "超时，进程已终止";
            }
            else if (exited)
            {
                exitCodeText = child.ExitCode.ToString();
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
        finally
        {
            TryDelete(scriptFile);
        }

        WriteLog(logPath, startedAt, exePath, privilege, budgetMs, script, state, exitCodeText, stdout, stderr);

        string privilegeNote = privilege.Length > 0 ? "，权限：" + privilege : "";

        context.Log(state switch
        {
            "已结束" => $"PowerShell 已结束：退出码 {exitCodeText}{privilegeNote}（日志：{logPath ?? "（未写：没有配置目录）"}）",
            "超时，进程已终止" => $"PowerShell 超出声明的 {budgetMs} 毫秒预算，已终止{privilegeNote}（日志：{logPath ?? "（未写：没有配置目录）"}）",
            _ => $"PowerShell 无法启动：{FirstLine(stderr)}{privilegeNote}（日志：{logPath ?? "（未写：没有配置目录）"}）",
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
    private static string AwaitText(Task<string>? task)
    {
        if (task is null) return "";

        try
        {
            return task.Wait(TimeSpan.FromSeconds(2)) ? task.Result : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>
    /// 把脚本写成临时 <c>.ps1</c>。**UTF-8 必须带 BOM**：PowerShell 5.1 在没有 BOM 时按 ANSI（本机 936）
    /// 读脚本文件，中文会变成乱码 —— 而脚本正文里出现中文是常态。
    /// </summary>
    private static string WriteScriptFile(string script)
    {
        string path = Path.Combine(Path.GetTempPath(), "kmt-shell-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }

    /// <summary>这一行会被 <see cref="ChildProcessSpec.Arguments"/> 原样交给 CreateProcess（自己加引号）。</summary>
    private static string BuildArguments(string scriptFile) =>
        "-NoProfile -ExecutionPolicy Bypass -File " + CommandLine.Quote(scriptFile);

    /// <summary>删掉临时脚本：删不掉不影响"脚本已经跑完"这个事实。</summary>
    private static void TryDelete(string? path)
    {
        if (path is null) return;

        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // 收尾失败不报错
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

    private static void WriteLog(string? logPath, DateTimeOffset startedAt, string exePath, string privilege,
        int budgetMs, string script, string state, string exitCodeText, string stdout, string stderr)
    {
        if (logPath is null) return;

        var text = new StringBuilder();
        text.AppendLine("Started : " + startedAt.ToString("yyyy-MM-dd HH:mm:ss zzz"));
        text.AppendLine("Exe     : " + exePath);
        text.AppendLine("Privilege: " + (privilege.Length > 0 ? privilege : "（未知）"));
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

    /// <summary>写日志之外的最后一件收尾：删临时脚本已由 <see cref="TryDelete"/> 负责（命中 finally）。</summary>
}
