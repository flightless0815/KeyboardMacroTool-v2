using System.Text;
using Microsoft.Win32;

namespace Kmt.App;

/// <summary>
/// 开机自启动项（当前用户的 <c>HKCU\...\CurrentVersion\Run</c>）。
///
/// 为什么放在界面里、而不是继续用命令行脚本：使用者每次都得手打一条命令，还得自己记住路径与参数 ——
/// 而这两样界面**本来就知道**（引擎 exe、`--profile`、`--config-dir` 都是它自己启动引擎时用的）。
///
/// 两条纪律：
///  · **注册表不是配置**：这一项不进草稿、不等 `Ctrl+S`，勾选即生效（界面上也这么写）；
///  · **不改 HKLM**：只给当前用户装，不需要管理员权限，也不会影响这台机器上的其他人。
/// </summary>
internal static class AutostartEntry
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Windows 在这里记"这一项是启用还是被禁用"（条目删掉后这条记录会留下，就是所谓的幽灵）。</summary>
    private const string ApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    /// <summary>条目名：默认实例用 <c>KMT</c>，其它实例用 <c>KMT.&lt;实例名&gt;</c>（多实例互不覆盖）。</summary>
    public static string NameFor(string? profile) =>
        string.IsNullOrWhiteSpace(profile) || string.Equals(profile, "default", StringComparison.OrdinalIgnoreCase)
            ? "KMT"
            : "KMT." + profile;

    /// <summary>
    /// 要写进注册表的命令行。**纯函数**：引号与参数顺序都能被自测钉住。
    ///
    /// `--allow-swallow` 一定带上：自启动起来的引擎若不允许吞键，改键与 leader 抢占都会静默失效
    /// （这个坑在 0.1.1 里踩过一次）。`--config-dir` 只在界面确实带着它时才写，否则让引擎用默认目录。
    /// </summary>
    public static string BuildCommand(string engineExe, string? profile, string? configDirectory)
    {
        var builder = new StringBuilder();
        builder.Append('"').Append(engineExe).Append('"');
        builder.Append(" --allow-swallow");

        if (!string.IsNullOrWhiteSpace(profile)) builder.Append(" --profile ").Append(profile);
        if (!string.IsNullOrWhiteSpace(configDirectory))
        {
            builder.Append(" --config-dir \"").Append(configDirectory).Append('"');
        }

        return builder.ToString();
    }

    /// <summary>
    /// 一条**旧版本残留**：条目名 + 当前值（可能为 null = 只有启用状态残留）+ 判定原因。
    /// </summary>
    public sealed record LegacyEntry(string Name, string? Value, string Reason);

    /// <summary>
    /// 判断某个自启动条目是不是"旧版本残留"（**纯函数**，便于自测）。
    ///
    /// 三条判据（使用者报过前两类）：
    ///  · 已知的旧名字：v1 的 <c>KeyboardMacroTool</c>、挂机时代的 <c>KmtEngineSoak</c>；
    ///  · 命令里是 <c>Kmt.Engine.exe</c> 但指向**别的副本**（例如旧解压目录 —— 那条会静默启动失败）；
    ///  · 只有启用状态、没有实体命令（幽灵记录）。
    /// **当前实例自己的条目名一律不动**（返回 null）—— 清理绝不误伤正在用的那一条。
    /// </summary>
    public static string? LegacyReason(string name, string? value, string currentName, string engineExe)
    {
        if (string.Equals(name, currentName, StringComparison.OrdinalIgnoreCase)) return null;

        if (string.Equals(name, "KeyboardMacroTool", StringComparison.OrdinalIgnoreCase)) return "旧版（v1）的自启动项";
        if (string.Equals(name, "KmtEngineSoak", StringComparison.OrdinalIgnoreCase)) return "挂机（soak）时代的自启动项";

        if (value is null)
        {
            // 幽灵记录只认"名字看起来是我们的"：StartupApproved 里躺着大量**别的软件**留下的启用状态
            // （实测本机就有 15 条：OneDrive / 微信 / QQ / Epic…），那些一条都不能碰 ——
            // 它们没有命令可看，名字是唯一的判据。
            bool looksOurs = name.StartsWith("KMT", StringComparison.OrdinalIgnoreCase);

            return looksOurs ? "只剩下启用状态记录（没有对应的自启动命令）" : null;
        }

        if (value.Contains("Kmt.Engine.exe", StringComparison.OrdinalIgnoreCase) &&
            !value.Contains(engineExe, StringComparison.OrdinalIgnoreCase))
        {
            return "指向别的引擎副本（不是当前这份）";
        }

        return null;
    }

    /// <summary>扫描出全部旧版本残留（只读；不删任何东西）。</summary>
    public static IReadOnlyList<LegacyEntry> FindLegacy(string currentName, string engineExe)
    {
        var found = new List<LegacyEntry>();

        try
        {
            var run = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false))
            {
                if (key is not null)
                {
                    foreach (string name in key.GetValueNames()) run[name] = key.GetValue(name) as string;
                }
            }

            foreach ((string name, string? value) in run)
            {
                if (LegacyReason(name, value, currentName, engineExe) is { } reason)
                {
                    found.Add(new LegacyEntry(name, value, reason));
                }
            }

            // 启用状态里那些"没有实体命令"的幽灵记录
            using RegistryKey? approved = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, writable: false);
            if (approved is not null)
            {
                foreach (string name in approved.GetValueNames())
                {
                    if (run.ContainsKey(name)) continue;
                    if (LegacyReason(name, null, currentName, engineExe) is { } reason)
                    {
                        found.Add(new LegacyEntry(name, null, reason));
                    }
                }
            }
        }
        catch
        {
            // 读不到就当没有残留：这是清理功能，不是关键路径
        }

        return found;
    }

    /// <summary>按名字删除（Run + 启用状态都清）。</summary>
    public static bool DeleteByName(string name, out string? error) => Delete(name, out error);

    /// <summary>已安装的命令行；<c>null</c> = 没有这一项。</summary>
    public static string? Read(string name)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(name) as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>写入（覆盖）自启动项。<paramref name="error"/> 非空表示失败原因。</summary>
    public static bool Write(string name, string command, out string? error)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            key.SetValue(name, command, RegistryValueKind.String);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 删除自启动项，并**顺手清掉同名的"启用状态"残留**。
    /// 不清的话任务管理器的启动列表里可能留一个没有实体的条目（v1 时代那条幽灵就是这么来的）。
    /// </summary>
    public static bool Delete(string name, out string? error)
    {
        try
        {
            using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
            {
                key?.DeleteValue(name, throwOnMissingValue: false);
            }

            using (RegistryKey? approved = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, writable: true))
            {
                approved?.DeleteValue(name, throwOnMissingValue: false);
            }

            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
