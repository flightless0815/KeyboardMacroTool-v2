namespace Kmt.Infrastructure.Processes;

/// <summary>一个"要打开的目标"在提权引擎下该走哪条路。</summary>
internal enum ChildProcessKind
{
    /// <summary>真正的可执行文件：CreateProcessWithTokenW 能直接起（PATH 里按名字找也算）。</summary>
    Executable,

    /// <summary>
    /// 只有 ShellExecute 才解析得了的目标：URL（<c>app://</c>）、快捷方式、脚本、文档、目录。
    /// 这类在提权引擎下要交给 explorer 转交，否则既起不来（CreateProcess 不认关联），
    /// 又会把 ShellExecute 的调用者权限（管理员）带给目标。
    /// </summary>
    ShellTarget,
}

/// <summary>
/// 目标分类（0.1.5.2）。**纯函数**，因为它是"提权引擎下 open_app 会不会又变成连坐"的分岔点，
/// 必须能在自测里逐条钉住。
///
/// 判断顺序本身就是规则：先认"根本不可能是 exe 的"（协议 URL、目录），再看扩展名，
/// 最后看"文件到底存不存在" —— 不存在但有 .exe 后缀的仍然当可执行文件交给系统去 PATH 里找，
/// 这样 <c>notepad.exe</c> 这种写法照旧能用。
/// </summary>
internal static class ChildProcessTarget
{
    /// <summary>这些后缀背后是"谁来解释它"而不是"它自己就是程序"。</summary>
    private static readonly string[] ShellExtensions =
    {
        ".lnk", ".url", ".bat", ".cmd", ".msi", ".ps1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".hta", ".scf", ".pif", ".application", ".cpl", ".scr",
    };

    internal static ChildProcessKind Classify(string path)
    {
        if (path is null) return ChildProcessKind.ShellTarget;

        string trimmed = path.Trim().Trim('"');
        if (trimmed.Length == 0) return ChildProcessKind.ShellTarget;

        try
        {
            // 1) 带协议头的（https:// app:// file:// ……）：只能交给 shell
            if (trimmed.Contains("://", StringComparison.Ordinal)) return ChildProcessKind.ShellTarget;

            // 2) 目录：交给 explorer 打开一个窗口
            if (Directory.Exists(trimmed)) return ChildProcessKind.ShellTarget;

            string extension = Path.GetExtension(trimmed).ToLowerInvariant();

            // 3) 明确的程序
            if (extension is ".exe" or ".com") return ChildProcessKind.Executable;

            // 4) 明确的"由谁解释"型后缀
            if (Array.IndexOf(ShellExtensions, extension) >= 0) return ChildProcessKind.ShellTarget;

            if (File.Exists(trimmed))
            {
                // 5) 已存在的文件：没有扩展名算程序（Windows 会自己补 .exe），否则按文档处理
                return extension.Length == 0 ? ChildProcessKind.Executable : ChildProcessKind.ShellTarget;
            }

            // 6) 不存在的裸名字：交给系统按 PATH 找（"notepad.exe" 这类写法就是这么来的）
            return extension.Length == 0 ? ChildProcessKind.Executable : ChildProcessKind.ShellTarget;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            // 连路径都解析不了的目标，交给 shell 去报它自己的错
            return ChildProcessKind.ShellTarget;
        }
    }
}
