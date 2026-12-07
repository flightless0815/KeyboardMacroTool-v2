using Kmt.Infrastructure.Interop;

namespace Kmt.Infrastructure.Input;

/// <summary>
/// "当前输入落在哪个桌面"的三态结论（0.2.0 S4）。
///
/// 为什么必须三态：0.1.5 把"打不开输入桌面"直接当成"不是我们的桌面"（<c>false</c>），
/// 于是"锁屏/UAC（本来就是 NotOurs，应当抑制判定)"与"权限不足打不开（根本不知道，不应当抑制也不应当判定）"
/// 被混成同一个值 —— 后一种情况下看门狗会一直**抑制**判定，钩子真被摘掉也发现不了。
/// </summary>
internal enum InputDesktopState
{
    /// <summary>输入走在我们的桌面上：存活判定有效。</summary>
    Ours,

    /// <summary>输入走在别的桌面上（锁屏 / UAC 安全桌面 / 会话切换）：不判定。</summary>
    NotOurs,

    /// <summary>探测本身不可用（打不开、名字取不到）：既不判定也不抑制，只计数。</summary>
    Unknown,
}

/// <summary>
/// "当前输入落在哪个桌面"的探测 —— 锁屏 / UAC 安全桌面 / 会话切换的识别依据。
///
/// **为什么必须有它**（2026-09-23 真机复盘，6 天 5 次看门狗触发）：Windows 在锁屏、UAC 安全桌面、
/// 会话切换期间**不会**把输入送给普通桌面的低级钩子，而 Raw Input 仍然照常到达我们的窗口。
/// 于是"钩子静默但 Raw 在流动"这个判据在那段时间里必然成立 —— 看门狗据此重装、弹"钩子被摘除"的提示，
/// 而真相是那段输入压根没走在我们的桌面上（09-19 判定前 2 秒前台正是 <c>LockApp</c>）。
///
/// 判据取"输入桌面的名字是否等于我们线程所在桌面的名字"：
///   · 一致 → 输入走在我们的桌面上，钩子理应收到事件，存活判定有效；
///   · 打不开（安全桌面期间非提权进程通常打不开）或名字不同 → 不判定。
///
/// 只在输入线程上、且**带缓存**地调用（一个事件一次内核往返太贵）：见 <see cref="InputHost"/> 的
/// <c>DesktopProbeTtlMs</c>。
/// </summary>
internal static class InputDesktopProbe
{
    /// <summary>DESKTOP_READOBJECTS | DESKTOP_SWITCHDESKTOP：只读地看一眼，不切桌面。</summary>
    private const uint DesiredAccess = 0x0001 | 0x0100;

    /// <summary>UOI_NAME。</summary>
    private const int UserObjectName = 2;

    private const int SmRemoteSession = 0x1000;

    /// <summary>本会话是不是远程桌面会话（远程时钩子与输入的形态不同，日志里要能区分）。</summary>
    public static bool IsRemoteSession() => NativeMethods.GetSystemMetrics(SmRemoteSession) != 0;

    /// <summary>
    /// 探测当前输入落在哪个桌面（S4：三态）。
    /// </summary>
    /// <param name="description">人类可读的说明（写日志用），例如 <c>Default（我们的：Default）</c>。</param>
    public static InputDesktopState ProbeCurrentInput(out string description)
    {
        IntPtr ourDesktop = NativeMethods.GetThreadDesktop(NativeMethods.GetCurrentThreadId());
        string ourName = NameOf(ourDesktop);
        if (ourName.Length == 0)
        {
            description = "取不到本线程的桌面名";
            return InputDesktopState.Unknown;
        }

        IntPtr inputDesktop = NativeMethods.OpenInputDesktop(0, false, DesiredAccess);
        if (inputDesktop == IntPtr.Zero)
        {
            // 安全桌面期间通常就是这里：打不开。也可能是权限不足 —— 分不清就不猜。
            description = "打不开（锁屏/UAC 安全桌面，或权限不足）";
            return InputDesktopState.Unknown;
        }

        try
        {
            string inputName = NameOf(inputDesktop);
            description = $"{inputName}（我们的：{ourName}）";

            if (inputName.Length == 0) return InputDesktopState.Unknown;

            return string.Equals(inputName, ourName, StringComparison.OrdinalIgnoreCase)
                ? InputDesktopState.Ours
                : InputDesktopState.NotOurs;
        }
        finally
        {
            NativeMethods.CloseDesktop(inputDesktop);
        }
    }

    private static string NameOf(IntPtr desktop)
    {
        if (desktop == IntPtr.Zero) return "";

        var buffer = new char[64];
        if (!NativeMethods.GetUserObjectInformationW(desktop, UserObjectName, buffer, (uint)(buffer.Length * sizeof(char)), out uint needed))
        {
            return "";
        }

        int length = (int)(needed / sizeof(char));
        while (length > 0 && buffer[length - 1] == '\0') length--;
        return length <= 0 ? "" : new string(buffer, 0, Math.Min(length, buffer.Length));
    }
}
