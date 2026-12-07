using System.Runtime.InteropServices;
using System.Text;

namespace Kmt.Infrastructure.Interop;

/// <summary>
/// 令牌探测与"带令牌创建进程"的 Win32 声明（0.1.5.2 的子进程降权）。
///
/// 与 <see cref="NativeMethods"/> 分开放：那边是 UI/输入（user32），这边是进程与令牌（kernel32 + advapi32），
/// 读日志时按"这条崩溃落在哪一类"直接分得开。
/// </summary>
internal static class ProcessNativeMethods
{
    // ---- 令牌访问权限 ----
    internal const uint TokenQuery = 0x0008;
    internal const uint TokenDuplicate = 0x0002;
    internal const uint MaximumAllowed = 0x02000000;

    /// <summary>TOKEN_INFORMATION_CLASS：镜像令牌（未提权的那一半）。</summary>
    internal const int TokenLinkedToken = 19;

    /// <summary>TOKEN_INFORMATION_CLASS：本令牌是不是提权的。</summary>
    internal const int TokenElevation = 20;

    internal const int SecurityImpersonation = 2;
    internal const int TokenPrimary = 1;

    // ---- 创建进程 ----
    internal const uint LogonWithProfile = 0x00000001;
    internal const uint CreateNoWindowFlag = 0x08000000;
    internal const uint StartfUseStdHandles = 0x00000100;

    // ---- 句柄与等待 ----
    internal const uint HandleFlagInherit = 0x00000001;
    internal const uint WaitObject0 = 0x00000000;
    internal const uint Infinite = 0xFFFFFFFF;
    internal const int StillActive = 259;

    // ---- NUL 设备（给子进程当 stdin：读到底就是 EOF，比塞一个无效句柄好）----
    internal const uint GenericRead = 0x80000000;
    internal const uint FileShareRead = 0x00000001;
    internal const uint FileShareWrite = 0x00000002;
    internal const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct StartupInfo
    {
        public int Cb;
        public string? LpReserved;
        public string? LpDesktop;
        public string? LpTitle;
        public int DwX;
        public int DwY;
        public int DwXSize;
        public int DwYSize;
        public int DwXCountChars;
        public int DwYCountChars;
        public int DwFillAttribute;
        public int DwFlags;
        public short WShowWindow;
        public short CbReserved2;
        public IntPtr LpReserved2;
        public IntPtr HStdInput;
        public IntPtr HStdOutput;
        public IntPtr HStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation
    {
        public IntPtr HProcess;
        public IntPtr HThread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    /// <summary>取 TOKEN_ELEVATION（一个 DWORD）。</summary>
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetTokenInformation(IntPtr tokenHandle, int informationClass, out int information, uint length, out uint returnedLength);

    /// <summary>取 TOKEN_LINKED_TOKEN（一个 HANDLE）。</summary>
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetTokenInformation(IntPtr tokenHandle, int informationClass, out IntPtr information, uint length, out uint returnedLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr tokenAttributes,
        int impersonationLevel, int tokenType, out IntPtr newToken);

    /// <summary>
    /// 用指定令牌创建进程。调用者需要 SE_IMPERSONATE 特权（管理员进程默认持有，不需要启用）。
    /// 命令行上限 1024 字符；STARTF_USESTDHANDLES 的标准句柄会原样传给子进程。
    /// </summary>
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateProcessWithTokenW(IntPtr token, uint logonFlags, string? applicationName,
        StringBuilder commandLine, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    /// <summary>普通的创建（token 传 0 时走这条：继承本进程令牌）。自测用它验证"同一套管道/句柄管线"。</summary>
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateProcessW(string? applicationName, StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreatePipe(out IntPtr readPipe, out IntPtr writePipe, IntPtr pipeAttributes, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
