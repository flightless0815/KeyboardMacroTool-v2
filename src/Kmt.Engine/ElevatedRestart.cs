using System.Diagnostics;

namespace Kmt.Engine;

/// <summary>
/// 托盘的两个重启入口：普通「重启」（0.1.5.2）与「以管理员身份重启（会弹 UAC）」（0.1.5.1）。
///
/// **为什么要有普通重启**：吞键偶尔会失效（实测极偶发，可能五六天才一次），重新装载引擎就恢复 ——
/// 这种时候需要的是一个"点一下就好"的开关，而不是先弹一次 UAC 再拿管理员权限跑下去。
///
/// **为什么要有提权重启**：界面里的「以管理员身份自启」管的是开机启动；但"现在就要提权跑一会儿"
/// 需要一个当前就能用的入口。
///
/// **为什么要经过一个 helper**：重启前后是同一个单实例名（互斥量），所以必须先让当前实例退出、
/// 再启动新实例。做法是让一个脱离的 PowerShell 等我们的进程退出（Wait-Process）之后再 Start-Process；
/// 提权那条只是多一个 <c>-Verb RunAs</c>（UAC 由系统显示；**取消了就只是没有引擎在跑**，
/// 所以提权那条在动手前会先确认一次，普通重启不需要确认）。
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
    ///
    /// 0.1.5.2 起实现收到契约层（<see cref="Kmt.Contracts.Actions.CommandLine"/>）：启动子进程与重启引擎
    /// 必须用同一套规则 —— "引号少了一层"是那种只在参数含空格时才爆炸的缺陷。
    /// </summary>
    public static string Quote(string argument) => Kmt.Contracts.Actions.CommandLine.Quote(argument);

    /// <summary>把参数拼成一行命令行（每个参数按需加引号）。纯函数。</summary>
    public static string BuildArguments(IEnumerable<string> arguments) =>
        Kmt.Contracts.Actions.CommandLine.Join(arguments);

    /// <summary>PowerShell 单引号字面量（内部的单引号要翻倍）。纯函数。</summary>
    public static string PowerShellLiteral(string text) => "'" + text.Replace("'", "''") + "'";

    /// <summary>
    /// 生成 helper 要执行的那行 PowerShell（**纯函数**，便于自测）：
    /// 等旧进程退出 → 用**当前权限**启动同一个 exe，并把原参数带回去。
    ///
    /// 0.1.5.2 的托盘「重启」用它：吞键偶发失效时点一下就好，不该为此弹一次 UAC。
    /// </summary>
    public static string BuildRestartCommand(string engineExe, IEnumerable<string> arguments, int processId)
    {
        string argumentsLine = BuildArguments(arguments);
        return $"Wait-Process -Id {processId} -Timeout 25 -ErrorAction SilentlyContinue; " +
               $"Start-Process -FilePath {PowerShellLiteral(engineExe)} " +
               $"-ArgumentList {PowerShellLiteral(argumentsLine)}";
    }

    /// <summary>
    /// 同上，但以管理员身份启动（0.1.5.1 的托盘「以管理员身份重启」）。
    /// 只差一个 <c>-Verb RunAs</c> —— 两种重启共用同一段等待/带参数逻辑，免得两处各写一遍。
    /// </summary>
    public static string BuildHelperCommand(string engineExe, IEnumerable<string> arguments, int processId) =>
        BuildRestartCommand(engineExe, arguments, processId) + " -Verb RunAs";

    /// <summary>
    /// 启动 helper（**不等待**）：它会在我们退出之后再启动新实例；
    /// <paramref name="elevated"/> 为 true 时其中会带 <c>-Verb RunAs</c>（由系统弹 UAC）。
    /// </summary>
    public static bool TryRestart(string engineExe, IEnumerable<string> arguments, int processId, bool elevated, out string error)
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
            startInfo.ArgumentList.Add(elevated
                ? BuildHelperCommand(engineExe, arguments, processId)
                : BuildRestartCommand(engineExe, arguments, processId));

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

    /// <summary>以管理员身份重启（0.1.5.1）；保留这个名字是因为它读起来比 <c>elevated: true</c> 更清楚。</summary>
    public static bool TryRestartElevated(string engineExe, IEnumerable<string> arguments, int processId, out string error) =>
        TryRestart(engineExe, arguments, processId, elevated: true, out error);
}
