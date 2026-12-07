using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Kmt.Contracts.Actions;
using Kmt.Infrastructure.Interop;
using Microsoft.Win32.SafeHandles;

namespace Kmt.Infrastructure.Processes;

/// <summary>
/// 启动子进程（0.1.5.2）。**同一份管线**处理三种权限：
///   · 引擎未提权 → 走原来的 <see cref="Process.Start(ProcessStartInfo)"/><c>(UseShellExecute=false)</c>：
///     与 0.1.5.1 逐字节相同，日常使用零风险；
///   · 引擎已提权、动作没要求管理员 → 用**镜像令牌**（未提权的那一半）创建进程，子进程回到普通权限；
///   · 动作要求管理员 → 引擎已提权就跟随（不弹 UAC）；引擎没提权就走 runas（弹 UAC）。
///
/// **为什么在引擎里做**：只有引擎知道自己是不是提权运行的；插件只该描述"启动什么"。
/// **为什么用 CreateProcessWithTokenW**：管理员进程默认持有 SE_IMPERSONATE，调用它不需要额外启用特权、
/// 也不弹 UAC；而 CreateProcessAsUser 要 SeAssignPrimaryToken（默认是关闭态，得自己 AdjustTokenPrivileges）。
///
/// 官方文档（CreateProcessWithTokenW，2023-02-02 版）有两句话直接决定了本文件的设计：
///   ① "If the dwFlags member of the STARTUPINFO structure specifies STARTF_USESTDHANDLES, the standard
///      handle fields are copied unchanged to the child process" —— 所以降权之后 powershell 仍能抓 stdout；
///   ② "The maximum length of this string is 1024 characters" —— 所以超长命令行在这里**明确报错**，
///      而不是让系统给出一个看不懂的失败。
/// </summary>
internal static class ChildProcessLauncher
{
    /// <summary>create-with-token 的命令行上限（文档写 1024；留点余量，别赌边界）。</summary>
    internal const int MaxTokenCommandLine = 1000;

    internal const string PrivilegeInherited = "跟随引擎（引擎未提权）";
    internal const string PrivilegeDowngraded = "降回普通权限（镜像令牌）";
    internal const string PrivilegeInheritedElevated = "跟随引擎（引擎已提权）";
    internal const string PrivilegeRunAs = "管理员（runas，输出不回传）";

    /// <summary>按 <see cref="ChildProcessSpec"/> 启动一个子进程。</summary>
    internal static IChildProcessHandle Start(ChildProcessSpec spec)
    {
        if (spec is null) throw new ArgumentNullException(nameof(spec));
        if (spec.FileName.Length == 0) throw new InvalidOperationException("要启动的程序路径为空");

        if (spec.Elevate) return StartElevated(spec);

        if (!EnginePrivilege.IsElevated) return StartInheriting(spec, PrivilegeInherited);

        if (!EnginePrivilege.TryOpenFilteredToken(out SafeTokenHandle? filtered, out string reason))
        {
            // 红线：拿不到镜像令牌就**拒绝启动**，绝不悄悄提权（那正是 0.1.5.1 被退版的原因）。
            throw new InvalidOperationException(RefusalMessage(spec.FileName, reason));
        }

        using (filtered)
        {
            return StartWithToken(filtered!.DangerousGetHandle(), spec, PrivilegeDowngraded);
        }
    }

    /// <summary>
    /// 动作明确要求管理员权限时。
    ///
    /// 引擎已提权 → 继承就是管理员，直接走普通创建（这样还能正常抓输出）；
    /// 引擎没提权 → 只能 runas，而 runas 走的是 ShellExecute，**拿不到重定向管道** ——
    /// 这里不假装能抓，句柄的 <see cref="IChildProcessHandle.Privilege"/> 会如实写明"输出不回传"。
    /// </summary>
    private static IChildProcessHandle StartElevated(ChildProcessSpec spec)
    {
        if (EnginePrivilege.IsElevated) return StartInheriting(spec, PrivilegeInheritedElevated);

        var info = new ProcessStartInfo(spec.FileName, spec.Arguments)
        {
            UseShellExecute = true,
            Verb = "runas",
        };

        try
        {
            Process process = Process.Start(info) ?? throw new InvalidOperationException("无法启动：" + spec.FileName);
            return new ManagedChildProcess(process, spec.RedirectStandardOutput, spec.RedirectStandardError, PrivilegeRunAs);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException(
                $"「{Path.GetFileName(spec.FileName)}」要求管理员权限：系统弹出的 UAC 被取消或未确认。", ex);
        }
    }

    /// <summary>继承引擎自己的令牌（未提权引擎、或已提权引擎且动作要求管理员）。行为与 0.1.5.1 一致。</summary>
    private static IChildProcessHandle StartInheriting(ChildProcessSpec spec, string privilege)
    {
        var info = new ProcessStartInfo(spec.FileName, spec.Arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = spec.CreateNoWindow,
            RedirectStandardOutput = spec.RedirectStandardOutput,
            RedirectStandardError = spec.RedirectStandardError,
        };

        Process process = Process.Start(info) ?? throw new InvalidOperationException("无法启动：" + spec.FileName);
        return new ManagedChildProcess(process, spec.RedirectStandardOutput, spec.RedirectStandardError, privilege);
    }

    /// <summary>
    /// 用指定令牌创建进程。**token 传 <see cref="IntPtr.Zero"/> 时走普通 CreateProcessW** ——
    /// 自测正是靠这一点，在没有提权引擎的环境里把管道/STARTUPINFO/退出码/终止这一整段真跑一遍。
    /// </summary>
    internal static IChildProcessHandle StartWithToken(IntPtr token, ChildProcessSpec spec, string privilege)
    {
        string target = spec.FileName.Trim().Trim('"');

        string? application = null;
        string? workingDirectory = null;
        if (target.Length > 0 && File.Exists(target))
        {
            application = Path.GetFullPath(target);
            workingDirectory = Path.GetDirectoryName(application);   // ShellExecute 的常规做法：工作目录就是程序所在目录
        }

        string commandLine = CommandLine.Compose(application ?? target, spec.Arguments);

        if (token != IntPtr.Zero && commandLine.Length > MaxTokenCommandLine)
        {
            throw new InvalidOperationException(
                $"命令行有 {commandLine.Length} 个字符，超过降权启动的 1024 字符上限。把参数改短再试" +
                "（例如把脚本体写进文件、命令行只传文件路径）。");
        }

        bool redirect = spec.RedirectStandardOutput || spec.RedirectStandardError;

        SafeFileHandle? stdoutRead = null, stdoutWrite = null, stderrRead = null, stderrWrite = null, stdinDevice = null;
        IntPtr processHandle = IntPtr.Zero;

        try
        {
            if (spec.RedirectStandardOutput && !CreatePipePair(out stdoutRead, out stdoutWrite)) ThrowCreateFailed("创建输出管道", spec);
            if (spec.RedirectStandardError && !CreatePipePair(out stderrRead, out stderrWrite)) ThrowCreateFailed("创建错误管道", spec);

            var startup = new ProcessNativeMethods.StartupInfo
            {
                Cb = Marshal.SizeOf<ProcessNativeMethods.StartupInfo>(),
            };

            if (redirect)
            {
                startup.DwFlags = (int)ProcessNativeMethods.StartfUseStdHandles;
                startup.HStdOutput = stdoutWrite?.DangerousGetHandle() ?? IntPtr.Zero;
                startup.HStdError = stderrWrite?.DangerousGetHandle() ?? IntPtr.Zero;

                // stdin 给个 NUL：脚本里万一读到输入，拿到的是 EOF，而不是一个无效句柄。
                stdinDevice = OpenNullDevice();
                startup.HStdInput = stdinDevice?.DangerousGetHandle() ?? IntPtr.Zero;
            }

            uint creationFlags = spec.CreateNoWindow ? ProcessNativeMethods.CreateNoWindowFlag : 0;

            bool created;
            ProcessNativeMethods.ProcessInformation info;
            int error;

            if (token == IntPtr.Zero)
            {
                created = ProcessNativeMethods.CreateProcessW(application, new StringBuilder(commandLine),
                    IntPtr.Zero, IntPtr.Zero, redirect, creationFlags, IntPtr.Zero, workingDirectory,
                    ref startup, out info);
                error = Marshal.GetLastWin32Error();
            }
            else
            {
                created = ProcessNativeMethods.CreateProcessWithTokenW(token, ProcessNativeMethods.LogonWithProfile,
                    application, new StringBuilder(commandLine), creationFlags, IntPtr.Zero, workingDirectory,
                    ref startup, out info);
                error = Marshal.GetLastWin32Error();
            }

            if (!created)
            {
                throw new InvalidOperationException(
                    $"无法启动「{Path.GetFileName(spec.FileName)}」：{DescribeWin32(error)}" +
                    ExplainCreateFailure(error, token != IntPtr.Zero));
            }

            // 成功：线程句柄用不上；进程句柄留给调用方（负责关闭）。
            NativeMethods.CloseHandle(info.HThread);
            processHandle = info.HProcess;

            // 子进程已经拿到自己的副本，我们立刻关掉写端 —— 否则读端永远等不到 EOF。
            CloseQuietly(ref stdoutWrite);
            CloseQuietly(ref stderrWrite);
            CloseQuietly(ref stdinDevice);

            StreamReader? output = stdoutRead is null ? null : new StreamReader(OpenReader(stdoutRead), OutputEncoding());
            stdoutRead = null;   // 所有权转给 StreamReader
            StreamReader? errors = stderrRead is null ? null : new StreamReader(OpenReader(stderrRead), OutputEncoding());
            stderrRead = null;

            var child = new TokenChildProcess(processHandle, info.ProcessId, output, errors, privilege);
            processHandle = IntPtr.Zero;   // 所有权转给句柄对象
            return child;
        }
        finally
        {
            CloseQuietly(ref stdoutWrite);
            CloseQuietly(ref stderrWrite);
            CloseQuietly(ref stdinDevice);
            CloseQuietly(ref stdoutRead);
            CloseQuietly(ref stderrRead);

            if (processHandle != IntPtr.Zero) NativeMethods.CloseHandle(processHandle);
        }
    }

    /// <summary>
    /// ShellExecute 语义的"打开一个东西"（open_app 插件走的就是这条）。
    ///
    /// 引擎未提权：与 0.1.5.1 完全一样（<c>Process.Start</c> + <c>UseShellExecute</c>），一个字节都没改。
    /// 引擎已提权：exe 类目标用镜像令牌降权启动；URL / 快捷方式 / 脚本 / 文档 / 目录交给
    /// **explorer 转交** —— explorer 是常驻的普通权限进程，由它再交给 shell 解析关联，
    /// 目标因此落回 medium（这也是"从管理员命令行里 explorer 打开文件是普通权限"的那个老办法）。
    /// </summary>
    internal static void LaunchShellStyle(string path, string arguments)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("要启动的程序路径为空");

        string detail = arguments ?? "";

        if (!EnginePrivilege.IsElevated)
        {
            Process.Start(new ProcessStartInfo(path, detail) { UseShellExecute = true });
            return;
        }

        if (ChildProcessTarget.Classify(path) == ChildProcessKind.Executable)
        {
            // 不设 CreateNoWindow：ShellExecute 打开控制台程序时会给它一个窗口，这里保持一致。
            using IChildProcessHandle child = Start(new ChildProcessSpec(path, detail) { CreateNoWindow = false });
            return;
        }

        if (detail.Length > 0)
        {
            // 只有 ShellExecute 才认的参数没法经 explorer 转交（explorer 不转发参数），
            // 与其悄悄把参数丢掉，不如说清楚。
            throw new InvalidOperationException(
                $"「{SafeName(path)}」这类目标（网址/快捷方式/脚本/文档/目录）在提权引擎下是经 explorer 转交打开的，" +
                "转交不保留启动参数。要么把参数写进快捷方式自己，要么改用 exe 路径来启动。");
        }

        Process.Start(new ProcessStartInfo(ExplorerPath(), CommandLine.Quote(path.Trim().Trim('"')))
        {
            UseShellExecute = true,
        });
    }

    private static string ExplorerPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>
    /// 拒绝启动时给使用者看的话。**必须给出两条出路** —— 只说"失败了"等于把问题丢回去。
    /// </summary>
    internal static string RefusalMessage(string fileName, string reason) =>
        $"「{SafeName(fileName)}」没有以普通权限启动：{reason}。" +
        "引擎当前是提权运行的，而把程序悄悄提权启动是不可接受的（0.1.5.1 就是因为这个被退版）。两条出路任选：" +
        "① 在这个动作里勾选「以管理员身份执行」（明确要求提权）；" +
        "② 不要用提权模式启动引擎（托盘的「重启」用的是当前权限）。";

    /// <summary>读子进程输出用的编码：与 .NET 自己给 <c>Process.StandardOutput</c> 选的一致。</summary>
    internal static Encoding OutputEncoding()
    {
        try
        {
            return Console.OutputEncoding;
        }
        catch (Exception)
        {
            return Encoding.Default;   // 没有控制台时可能取不到；退回默认编码，与 BCL 的兜底一致
        }
    }

    private static string SafeName(string fileName)
    {
        try
        {
            string name = Path.GetFileName(fileName);
            return name.Length > 0 ? name : fileName;
        }
        catch (ArgumentException)
        {
            return fileName;
        }
    }

    private static string ExplainCreateFailure(int error, bool usedToken)
    {
        if (error == 1314)
        {
            return "（ERROR_PRIVILEGE_NOT_HELD：当前进程没有 SE_IMPERSONATE 特权。以管理员身份运行引擎后才会具备）";
        }

        if (usedToken && error == 1058)
        {
            return "（ERROR_SERVICE_DISABLED：Secondary Logon 服务被停用了，降权启动依赖它）";
        }

        if (error == 2)
        {
            return "（系统找不到这个文件）";
        }

        if (error == 740)
        {
            return "（这个程序要求管理员权限。请在动作里勾选「以管理员身份执行」）";
        }

        return "";
    }

    private static string DescribeWin32(int code) =>
        code == 0 ? "错误码 0（系统没有给出原因）" : "错误 " + code + "：" + new Win32Exception(code).Message;

    private static void ThrowCreateFailed(string what, ChildProcessSpec spec) =>
        throw new InvalidOperationException(
            what + "失败（" + DescribeWin32(Marshal.GetLastWin32Error()) + "）：" + SafeName(spec.FileName));

    /// <summary>
    /// 建一对匿名管道：**读端不可继承**（否则子进程也攥着读端，父进程永远等不到 EOF），
    /// 写端可继承（子进程要把它当 stdout/stderr）。
    /// </summary>
    private static bool CreatePipePair(out SafeFileHandle? read, out SafeFileHandle? write)
    {
        read = null;
        write = null;

        if (!ProcessNativeMethods.CreatePipe(out IntPtr hRead, out IntPtr hWrite, IntPtr.Zero, 0)) return false;

        bool ok = ProcessNativeMethods.SetHandleInformation(hRead, ProcessNativeMethods.HandleFlagInherit, 0)
                  && ProcessNativeMethods.SetHandleInformation(
                      hWrite, ProcessNativeMethods.HandleFlagInherit, ProcessNativeMethods.HandleFlagInherit);

        if (!ok)
        {
            NativeMethods.CloseHandle(hRead);
            NativeMethods.CloseHandle(hWrite);
            return false;
        }

        read = new SafeFileHandle(hRead, ownsHandle: true);
        write = new SafeFileHandle(hWrite, ownsHandle: true);
        return true;
    }

    private static SafeFileHandle? OpenNullDevice()
    {
        IntPtr handle = ProcessNativeMethods.CreateFileW("NUL", ProcessNativeMethods.GenericRead,
            ProcessNativeMethods.FileShareRead | ProcessNativeMethods.FileShareWrite,
            IntPtr.Zero, ProcessNativeMethods.OpenExisting, 0, IntPtr.Zero);

        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return null;

        ProcessNativeMethods.SetHandleInformation(
            handle, ProcessNativeMethods.HandleFlagInherit, ProcessNativeMethods.HandleFlagInherit);

        return new SafeFileHandle(handle, ownsHandle: true);
    }

    private static FileStream OpenReader(SafeFileHandle handle) => new(handle, FileAccess.Read, 4096, isAsync: false);

    private static void CloseQuietly(ref SafeFileHandle? handle)
    {
        SafeFileHandle? current = handle;
        handle = null;

        try
        {
            current?.Dispose();
        }
        catch (Exception)
        {
            // 收尾失败不影响已经启动的进程
        }
    }

    /// <summary>普通的 Process 包装（继承令牌 / runas 两种来源都用它）。</summary>
    private sealed class ManagedChildProcess : IChildProcessHandle
    {
        private readonly Process _process;
        private readonly bool _redirectOutput;
        private readonly bool _redirectError;
        private bool _disposed;

        public ManagedChildProcess(Process process, bool redirectOutput, bool redirectError, string privilege)
        {
            _process = process;
            _redirectOutput = redirectOutput;
            _redirectError = redirectError;
            Privilege = privilege;
        }

        public string Privilege { get; }

        public int ProcessId => _process.Id;

        public TextReader? StandardOutput => _redirectOutput ? _process.StandardOutput : null;

        public TextReader? StandardError => _redirectError ? _process.StandardError : null;

        public bool HasExited => _process.HasExited;

        public int ExitCode => _process.ExitCode;

        public bool WaitForExit() => WaitForExit(-1);

        public bool WaitForExit(int milliseconds)
        {
            if (milliseconds < 0)
            {
                _process.WaitForExit();
                return true;
            }

            return _process.WaitForExit(milliseconds);
        }

        public void Kill()
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // 进程可能刚好自己结束了；杀不掉不是错误（与 0.1.5.1 的 TryKill 同口径）。
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _process.Dispose();
        }
    }

    /// <summary>用镜像令牌创建出来的进程：句柄是自己拿的，读写端也是自己接的管道。</summary>
    private sealed class TokenChildProcess : IChildProcessHandle
    {
        private readonly SafeProcessHandle _process;
        private readonly StreamReader? _output;
        private readonly StreamReader? _errors;
        private bool _disposed;

        public TokenChildProcess(IntPtr processHandle, int processId, StreamReader? output, StreamReader? errors, string privilege)
        {
            _process = new SafeProcessHandle(processHandle, ownsHandle: true);
            ProcessId = processId;
            _output = output;
            _errors = errors;
            Privilege = privilege;
        }

        public string Privilege { get; }

        public int ProcessId { get; }

        public TextReader? StandardOutput => _output;

        public TextReader? StandardError => _errors;

        public bool HasExited => WaitForExit(0);

        public int ExitCode
        {
            get
            {
                if (!ProcessNativeMethods.GetExitCodeProcess(_process.DangerousGetHandle(), out uint code))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                return unchecked((int)code);
            }
        }

        public bool WaitForExit() => WaitForExit(-1);

        public bool WaitForExit(int milliseconds)
        {
            uint timeout = milliseconds < 0 ? ProcessNativeMethods.Infinite : (uint)milliseconds;
            return ProcessNativeMethods.WaitForSingleObject(_process.DangerousGetHandle(), timeout)
                   == ProcessNativeMethods.WaitObject0;
        }

        public void Kill()
        {
            // 先按 pid 走一遍"杀进程树"（.NET 会连子进程一起收掉，与 0.1.5.1 的 entireProcessTree 同口径）；
            // 够不着（已经退出、或者按 pid 打开失败）就退回 TerminateProcess 自己的句柄。
            try
            {
                using Process process = Process.GetProcessById(ProcessId);
                process.Kill(entireProcessTree: true);
                return;
            }
            catch (Exception)
            {
                // 落到下面
            }

            ProcessNativeMethods.TerminateProcess(_process.DangerousGetHandle(), 1);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                _output?.Dispose();
                _errors?.Dispose();
            }
            catch (Exception)
            {
                // 收尾失败不影响退出
            }

            _process.Dispose();
        }
    }
}
