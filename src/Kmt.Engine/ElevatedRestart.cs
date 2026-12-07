using System.Diagnostics;
using System.Text;

namespace Kmt.Engine;

/// <summary>
/// 托盘「以管理员身份重启（会弹 UAC）」（0.1.5.1）。
///
/// **为什么要有它**：界面里的「以管理员身份自启」管的是开机启动；但"现在就要提权跑一会儿"
/// （例如要启动一个 manifest 要求 requireAdministrator 的程序）需要一个当前就能用的入口。
///
/// **为什么要经过一个 helper**：重启前后是同一个单实例名（互斥量），所以必须先让当前实例退出、
/// 再以管理员身份启动新实例。做法是让一个脱离的 PowerShell 等我们的进程退出（Wait-Process）之后再
/// <c>Start-Process -Verb RunAs</c>。UAC 弹窗由系统显示；**取消了就只是没有引擎在跑**，
/// 所以托盘在动手前会先确认一次。
///
/// 参数按 Windows 命令行规则重新加引号（<see cref="Quote"/>），profile / config-dir / allow-swallow
/// 这些原样带过去 —— 否则重启后会变成"另一个实例"或丢了吞键设置。
/// </summary>
internal static class ElevatedRestart
{
    /// <summary>PowerShell 的绝对路径（与 Shell 插件那次同源：不靠 PATH 解析）。</summary>
    public static string PowerShellPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>
    /// 按 Windows 的命令行规则给一个参数加引号（**纯函数**，便于自测）：
    /// 只在含空白或引号时才加，反斜杠按标准算法翻倍。
    /// </summary>
    public static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(char.IsWhiteSpace) && !argument.Contains('"'))
        {
            return argument;
        }

        var builder = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                builder.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }

            builder.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }

        return builder.Append('\\', backslashes * 2).Append('"').ToString();
    }

    /// <summary>把参数拼成一行命令行（每个参数按需加引号）。纯函数。</summary>
    public static string BuildArguments(IEnumerable<string> arguments) =>
        string.Join(" ", arguments.Select(Quote));

    /// <summary>PowerShell 单引号字面量（内部的单引号要翻倍）。纯函数。</summary>
    public static string PowerShellLiteral(string text) => "'" + text.Replace("'", "''") + "'";

    /// <summary>
    /// 生成 helper 要执行的那行 PowerShell（**纯函数**，便于自测）：
    /// 等旧进程退出 → 以管理员身份启动同一个 exe，并把原参数带回去。
    /// </summary>
    public static string BuildHelperCommand(string engineExe, IEnumerable<string> arguments, int processId)
    {
        string argumentsLine = BuildArguments(arguments);
        return $"Wait-Process -Id {processId} -Timeout 25 -ErrorAction SilentlyContinue; " +
               $"Start-Process -FilePath {PowerShellLiteral(engineExe)} " +
               $"-ArgumentList {PowerShellLiteral(argumentsLine)} -Verb RunAs";
    }

    /// <summary>
    /// 启动 helper（**不等待**）：它会在我们退出之后再弹 UAC、再启动新实例。
    /// </summary>
    public static bool TryRestartElevated(string engineExe, IEnumerable<string> arguments, int processId, out string error)
    {
        error = "";

        if (!File.Exists(PowerShellPath))
        {
            error = $"找不到 {PowerShellPath}";
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo(PowerShellPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(BuildHelperCommand(engineExe, arguments, processId));

            using Process? helper = Process.Start(startInfo);
            if (helper is null)
            {
                error = "无法启动重启助手进程";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "启动重启助手失败：" + ex.Message;
            return false;
        }
    }
}
