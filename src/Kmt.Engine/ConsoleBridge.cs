using System.Runtime.InteropServices;

namespace Kmt.Engine;

/// <summary>
/// 引擎以 WinExe 运行（常驻进程不该有控制台窗口），但 <c>--report</c> 等场景需要输出到
/// 调用者的控制台，因此按需附加到父进程控制台。
/// </summary>
internal static class ConsoleBridge
{
    private const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint dwProcessId);

    private static bool _attached;

    public static void Attach()
    {
        if (_attached) return;
        _attached = true;

        if (!AttachConsole(AttachParentProcess)) return;

        var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(stdout);

        var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
        Console.SetError(stderr);
    }

    public static void WriteLine(string text = "") => Console.WriteLine(text);
}
