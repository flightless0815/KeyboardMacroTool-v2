using Kmt.Contracts.Actions;
using Kmt.Infrastructure.Processes;

namespace Kmt.Stability.Harness;

/// <summary>
/// 子进程启动管线（0.1.5.2 的子进程降权）的自测。
///
/// 这一段之所以能在**没有提权引擎**的环境里真跑，靠的是
/// <see cref="ChildProcessLauncher.StartWithToken"/> 的一个设计：token 传 0 就走普通 CreateProcessW，
/// 而管道、STARTUPINFO、退出码、终止是**同一份代码**。所以这里验的是全套管线，
/// 唯一没验到的只剩"令牌本身"（沙箱里不可能有提权引擎）—— 那部分写进了真机验收清单，不在这里假装验过。
/// </summary>
internal static class ChildProcessTests
{
    public static int Run(string root)
    {
        bool ok = true;

        ok &= CommandLineRules();
        ok &= SpecDefaults();
        ok &= TargetClassification();
        ok &= RefusalMessageHasTwoWaysOut();
        ok &= RealChildProcessWithRedirectedOutput(root);
        ok &= KillStopsRunningChild(root);
        ok &= UnelevatedEnginePathStillWorks(root);

        return ok ? 0 : 1;
    }

    /// <summary>Windows 命令行加引号的规则（纯函数）。</summary>
    private static bool CommandLineRules()
    {
        bool ok = true;

        ok &= Check(CommandLine.Quote("notepad.exe") == "notepad.exe", "没有空白和引号的参数不加引号");
        ok &= Check(CommandLine.Quote(@"C:\Program Files\a.exe") == "\"C:\\Program Files\\a.exe\"",
            "含空白的参数要加引号");
        ok &= Check(CommandLine.Quote("") == "\"\"", "空参数也要变成一对空引号（否则会被当成没有参数）");
        ok &= Check(CommandLine.Quote("a\"b") == "\"a\\\"b\"", "内部引号要转义成 \\\"");
        ok &= Check(CommandLine.Quote(@"C:\dir\") == @"C:\dir\", "结尾反斜杠但无空白时原样返回");
        ok &= Check(CommandLine.Quote(@"C:\a b\") == "\"C:\\a b\\\\\"",
            "结尾反斜杠在引号前面要翻倍（少一层就会被吃掉）");
        ok &= Check(CommandLine.Compose(@"C:\Program Files\x.exe", "-a 1") == @"""C:\Program Files\x.exe"" -a 1",
            "程序名该加引号就加，参数原样跟在后面");
        ok &= Check(CommandLine.Join(new[] { "a", "b c" }) == "a \"b c\"", "逐个加引号再拼");

        Console.WriteLine(ok ? "  ChildProcess：命令行规则通过" : "  ChildProcess：命令行规则不通过");
        return ok;
    }

    /// <summary>默认值就是 0.1.5.2 的口径：不要求提权、不弹窗、不重定向。</summary>
    private static bool SpecDefaults()
    {
        var spec = new ChildProcessSpec("x.exe");

        bool ok = Check(!spec.Elevate, "默认不要求管理员（宁可普通，不可悄悄提权）");
        ok &= Check(spec.CreateNoWindow, "默认不弹控制台窗口");
        ok &= Check(!spec.RedirectStandardOutput && !spec.RedirectStandardError, "默认不重定向输出");
        ok &= Check(spec.Arguments.Length == 0, "默认没有参数");

        var elevated = new ChildProcessSpec("  y.exe  ") { Elevate = true };
        ok &= Check(elevated.FileName == "y.exe", "程序名两端的空白要去掉");
        ok &= Check(elevated.Elevate, "显式要求管理员时 Elevate 为真");

        return ok;
    }

    /// <summary>
    /// 提权引擎下的目标分类（纯函数）：exe 走令牌降权，其余交 explorer 转交。
    /// 分错了就等于"要么起不来、要么又把管理员身份传给了目标"。
    /// </summary>
    private static bool TargetClassification()
    {
        bool ok = true;

        static bool IsExe(string path) => ChildProcessTarget.Classify(path) == ChildProcessKind.Executable;
        static bool IsShell(string path) => ChildProcessTarget.Classify(path) == ChildProcessKind.ShellTarget;

        ok &= Check(IsExe("notepad.exe"), "PATH 里的裸名字（.exe 后缀）算可执行文件");
        ok &= Check(IsExe(@"C:\Program Files\App\app.exe"), "绝对路径的 .exe 算可执行文件");
        ok &= Check(IsExe(@"  ""C:\a b\x.EXE""  "), "两端空白与引号要去掉，扩展名不分大小写");
        ok &= Check(IsExe("foo"), "不存在的裸名字仍交给 CreateProcess 去 PATH 里找");
        ok &= Check(IsShell("app://run/440"), "协议 URL 只能交给 shell");
        ok &= Check(IsShell("https://example.com/a"), "网址同理");
        ok &= Check(IsShell(@"D:\Demo\shortcut.lnk"), ".lnk 交给 shell（不是它自己就是程序）");
        ok &= Check(IsShell(@"C:\x\run.bat"), ".bat 需要解释器 -> 交给 shell");
        ok &= Check(IsShell(@"C:\x\install.msi"), ".msi 由 msiexec 处理 -> 交给 shell");
        ok &= Check(IsShell(@"C:\x\doc.pdf"), "文档按关联程序打开 -> 交给 shell");
        ok &= Check(IsShell(Environment.SystemDirectory ?? @"C:\Windows\System32"),
            "目录交给 explorer 打开（这条依赖系统目录一定存在）");
        ok &= Check(IsShell(""), "空目标不算可执行文件（调用方前面还会拒绝一次）");

        return ok;
    }

    /// <summary>拒绝启动时的文案必须给出两条出路（只说"失败了"等于把问题丢回去）。</summary>
    private static bool RefusalMessageHasTwoWaysOut()
    {
        string message = ChildProcessLauncher.RefusalMessage(@"C:\Apps\Foo.exe", "系统没有提供未提权的镜像令牌");

        bool ok = Check(message.Contains("Foo.exe", StringComparison.Ordinal), "文案要点名是哪个程序");
        ok &= Check(message.Contains("系统没有提供未提权的镜像令牌", StringComparison.Ordinal), "文案要带上失败原因");
        ok &= Check(message.Contains("以管理员身份执行", StringComparison.Ordinal), "出路 ①：动作里显式要求提权");
        ok &= Check(message.Contains("提权模式", StringComparison.Ordinal), "出路 ②：不要用提权模式启动引擎");

        return ok;
    }

    /// <summary>
    /// 真跑一次：CreateProcessW（token = 0）那一段 —— 管道、STARTUPINFO、抓 stdout、退出码。
    /// 降权路径与它共用同一个函数，所以这一段过了，管道那一半就有了证据。
    /// </summary>
    private static bool RealChildProcessWithRedirectedOutput(string root)
    {
        string cmd = SystemCommand();
        if (!File.Exists(cmd))
        {
            Console.WriteLine("  [跳过] 找不到 cmd.exe，无法验证子进程管线");
            return true;
        }

        var spec = new ChildProcessSpec(cmd, "/c echo hello-from-child") { RedirectStandardOutput = true, RedirectStandardError = true };

        bool ok;
        using (IChildProcessHandle child = ChildProcessLauncher.StartWithToken(IntPtr.Zero, spec, "自测（CreateProcessW）"))
        {
            string stdout = child.StandardOutput?.ReadToEnd() ?? "";
            string stderr = child.StandardError?.ReadToEnd() ?? "";
            bool exited = child.WaitForExit(20_000);

            ok = Check(exited, "子进程应当在 20 秒内结束");
            ok &= Check(child.ProcessId > 0, $"应当拿到进程 id（实际 {child.ProcessId}）");
            ok &= Check(stdout.Contains("hello-from-child", StringComparison.Ordinal),
                $"stdout 要真的抓到（这次是：{Trim(stderr)}）");
            ok &= Check(child.ExitCode == 0, $"退出码应当是 0（实际 {child.ExitCode}）");
        }

        // 再验一次"不带重定向"也不会把引擎的句柄弄坏
        using (IChildProcessHandle child = ChildProcessLauncher.StartWithToken(
                   IntPtr.Zero, new ChildProcessSpec(cmd, "/c exit 7"), "自测（无重定向）"))
        {
            ok &= Check(child.WaitForExit(20_000), "不重定向时也要能等到退出");
            ok &= Check(child.ExitCode == 7, $"不重定向时退出码也要如实拿到（实际 {child.ExitCode}）");
            ok &= Check(child.StandardOutput is null, "没要求重定向时 StandardOutput 必须是 null（不能假装有）");
        }

        return ok;
    }

    /// <summary>取消/超时时要能真把这个子进程杀干净。</summary>
    private static bool KillStopsRunningChild(string root)
    {
        string cmd = SystemCommand();
        if (!File.Exists(cmd)) return true;

        using IChildProcessHandle child = ChildProcessLauncher.StartWithToken(
            IntPtr.Zero, new ChildProcessSpec(cmd, "/c ping -n 30 127.0.0.1"), "自测（终止）");

        bool ok = Check(!child.HasExited, "刚起来的 ping 应当还在跑");
        child.Kill();
        ok &= Check(child.WaitForExit(10_000), "终止之后应当很快退出");
        return ok;
    }

    /// <summary>
    /// 引擎未提权时走的是老路径（Process.Start）—— 必须与降权路径表现一致：
    /// 同样能抓输出、同样如实说明权限。提权机器上这个用例会走真正的降权路径，等于顺带验了一次。
    /// </summary>
    private static bool UnelevatedEnginePathStillWorks(string root)
    {
        string cmd = SystemCommand();
        if (!File.Exists(cmd)) return true;

        bool ok;
        try
        {
            using IChildProcessHandle child = ChildProcessLauncher.Start(
                new ChildProcessSpec(cmd, "/c echo hello-from-engine") { RedirectStandardOutput = true });

            string stdout = child.StandardOutput?.ReadToEnd() ?? "";
            bool exited = child.WaitForExit(20_000);

            ok = Check(exited, "老路径也应当能等到退出");
            ok &= Check(stdout.Contains("hello-from-engine", StringComparison.Ordinal), "老路径也要能抓到 stdout");
            ok &= Check(child.Privilege.Length > 0, "句柄必须如实说明这次子进程是什么权限");
            Console.WriteLine($"         引擎权限：{(EnginePrivilege.IsElevated ? "管理员" : "普通用户")}；" +
                              $"子进程权限：{child.Privilege}");
        }
        catch (InvalidOperationException ex)
        {
            // 提权引擎 + 拿不到镜像令牌：这正是"拒绝启动并报错"的红线，属于如实行为
            Console.WriteLine("         （引擎是提权运行且没有镜像令牌，按红线拒绝启动）" + ex.Message);
            ok = true;
        }

        return ok;
    }

    private static string SystemCommand() =>
        Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "cmd.exe");

    private static string Trim(string text)
    {
        string oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length > 120 ? oneLine[..120] + "…" : oneLine;
    }

    private static bool Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  [OK]   " : "  [FAIL] ") + what);
        return condition;
    }
}
