using System.ComponentModel;
using System.Diagnostics;
using System.Xml.Linq;

namespace Kmt.App;

/// <summary>
/// 「以管理员身份自启（跳过 UAC）」的计划任务（0.1.5.1）。
///
/// **为什么用计划任务**：HKCU\...\Run 无法在开机时把程序提权启动 —— 要么每次都弹 UAC，要么被忽略。
/// 计划任务带 <c>/RL HIGHEST</c> 才是"以管理员身份、且不弹 UAC"的官方做法。
///
/// **为什么由界面提权**：注册最高权限任务本身需要管理员权限，所以勾选/取消时界面会**提权一次**
/// （UAC 弹一次），之后开机启动不再弹。注意运行时**不能**依赖 <c>tools\*.ps1</c>（该目录不进安装包），
/// 所以这里直接调用系统自带的 <c>schtasks.exe</c>，并且用**绝对路径**（与 PowerShell 那次的教训同源：
/// 这个进程的 PATH 解析曾经失败过）。
///
/// 查询（-Query）不需要提权；创建/删除需要。
/// </summary>
internal static class ElevatedAutostart
{
    /// <summary>计划任务名。与 <c>tools\autostart-task.ps1</c> 的默认名保持一致。</summary>
    public const string TaskName = "KMT Engine (elevated)";

    /// <summary>schtasks.exe 的绝对路径（不靠 PATH 解析）。</summary>
    public static string SchtasksPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");

    /// <summary>
    /// 创建任务的参数（**纯函数**，便于自测）。
    /// <c>/SC ONLOGON</c> = 登录时触发；<c>/RL HIGHEST</c> = 以最高权限运行（这才是"跳过 UAC"）；
    /// <c>/F</c> = 覆盖同名任务。
    /// </summary>
    /// <param name="engineCommandLine">引擎的完整命令行（exe + 参数），直接来自 <c>AutostartEntry.BuildCommand</c>。</param>
    public static string BuildCreateArguments(string engineCommandLine) =>
        $"/Create /TN \"{TaskName}\" /TR \"{engineCommandLine}\" /SC ONLOGON /RL HIGHEST /F";

    /// <summary>删除任务的参数（纯函数）。</summary>
    public static string BuildDeleteArguments() => $"/Delete /TN \"{TaskName}\" /F";

    /// <summary>查询任务的参数（纯函数）：要 XML 才能看出 RunLevel 是不是 Highest。</summary>
    public static string BuildQueryArguments() => $"/Query /TN \"{TaskName}\" /XML";

    /// <summary>任务当前状态；不存在时 <see cref="Exists"/> 为 false。</summary>
    public readonly record struct Status(bool Exists, string Command, string Arguments, bool Highest, string Error)
    {
        /// <summary>
        /// 任务是否指向这个引擎可执行文件（换版本/换目录后要能看出来）。
        /// 注意 schtasks 的 XML 里 <c>&lt;Command&gt;</c> 是**不带引号**的 exe 路径（引号在 Arguments 里），
        /// 所以这里按"去引号后相等"比较，而不是"以引号开头"。
        /// </summary>
        public bool PointsAt(string engineExe) =>
            Exists && engineExe.Length > 0 &&
            string.Equals(Command.Trim().Trim('"'), engineExe.Trim().Trim('"'), StringComparison.OrdinalIgnoreCase);

        public string Describe() => Exists
            ? $"已安装：{Command} {Arguments}（{(Highest ? "最高权限，登录不弹 UAC" : "普通权限")}）"
            : "未安装";
    }

    /// <summary>
    /// 解析 <c>schtasks /Query /XML</c> 的输出（**纯函数**，便于自测）。
    /// 只看三样：Command、Arguments、RunLevel。
    /// </summary>
    public static Status ParseTaskXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return new Status(false, "", "", false, "任务定义是空的");

        try
        {
            XDocument document = XDocument.Parse(xml);
            XNamespace ns = document.Root?.Name.Namespace ?? XNamespace.None;

            string command = document.Descendants(ns + "Command").FirstOrDefault()?.Value ?? "";
            string arguments = document.Descendants(ns + "Arguments").FirstOrDefault()?.Value ?? "";
            string runLevel = document.Descendants(ns + "RunLevel").FirstOrDefault()?.Value ?? "";

            return new Status(true, command, arguments,
                string.Equals(runLevel, "Highest", StringComparison.OrdinalIgnoreCase), "");
        }
        catch (Exception ex)
        {
            return new Status(false, "", "", false, "任务定义无法解析：" + ex.Message);
        }
    }

    /// <summary>查询任务（不提权）。查不到就是"未安装"，不算错误。</summary>
    public static Status Query()
    {
        try
        {
            var startInfo = new ProcessStartInfo(SchtasksPath, BuildQueryArguments())
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using Process? process = Process.Start(startInfo);
            if (process is null) return new Status(false, "", "", false, "无法启动 schtasks.exe");

            string output = process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            if (!process.WaitForExit(15_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* 收尾失败不影响判据 */ }
                return new Status(false, "", "", false, "查询计划任务超时");
            }

            // 任务不存在时 schtasks 返回非 0（并往 stderr 抱怨"找不到"）：这是"未安装"，不是故障。
            if (process.ExitCode != 0) return new Status(false, "", "", false, "");

            return ParseTaskXml(output);
        }
        catch (Exception ex)
        {
            return new Status(false, "", "", false, "查询计划任务失败：" + ex.Message);
        }
    }

    /// <summary>创建（覆盖）计划任务 —— 需要提权，会弹一次 UAC。</summary>
    public static bool Install(string engineCommandLine, out string error) =>
        RunElevated(BuildCreateArguments(engineCommandLine), out error);

    private static Status _cache = new(false, "", "", false, "");
    private static long _cacheAtMs;

    /// <summary>
    /// 带缓存的查询（默认 5 秒）。状态栏每次刷新都去起一个 schtasks 进程太贵；
    /// 勾选/取消之后调用 <see cref="InvalidateCache"/> 立刻读到新状态。
    /// </summary>
    public static Status QueryCached(int ttlMs = 5_000)
    {
        long now = Environment.TickCount64;
        if (_cacheAtMs != 0 && now - _cacheAtMs < ttlMs) return _cache;

        _cache = Query();
        _cacheAtMs = now;
        return _cache;
    }

    /// <summary>让缓存失效（计划任务刚被改动过时必须调用）。</summary>
    public static void InvalidateCache() => _cacheAtMs = 0;

    /// <summary>删除计划任务 —— 需要提权，会弹一次 UAC。</summary>
    public static bool Remove(out string error) => RunElevated(BuildDeleteArguments(), out error);

    /// <summary>
    /// 以管理员身份跑一次 schtasks（UAC 弹窗由系统显示）。
    /// 用户取消 UAC 不是"故障"：返回 false 并给出明确原因，调用方据此回滚界面状态。
    /// </summary>
    private static bool RunElevated(string arguments, out string error)
    {
        error = "";

        if (!File.Exists(SchtasksPath))
        {
            error = $"找不到 {SchtasksPath}";
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo(SchtasksPath, arguments)
            {
                UseShellExecute = true,          // RunAs 需要 ShellExecute
                Verb = "runas",                  // 触发 UAC
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                error = "无法启动 schtasks.exe";
                return false;
            }

            if (!process.WaitForExit(120_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* 收尾失败不影响判据 */ }
                error = "计划任务操作超时（120 秒）";
                return false;
            }

            if (process.ExitCode == 0) return true;

            error = $"schtasks 返回 {process.ExitCode}（计划任务未改动）";
            return false;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 1223 = ERROR_CANCELLED：用户在 UAC 弹窗上点了"否"。
            error = "已取消 UAC 授权（计划任务未改动）";
            return false;
        }
        catch (Exception ex)
        {
            error = "计划任务操作失败：" + ex.Message;
            return false;
        }
    }
}
