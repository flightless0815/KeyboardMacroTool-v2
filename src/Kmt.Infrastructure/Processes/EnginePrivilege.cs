using System.ComponentModel;
using System.Runtime.InteropServices;
using Kmt.Infrastructure.Interop;
using Microsoft.Win32.SafeHandles;

namespace Kmt.Infrastructure.Processes;

/// <summary>
/// "引擎自己是不是提权运行的"以及"有没有可用的未提权镜像令牌"（0.1.5.2）。
///
/// 为什么用 TokenElevation 而不是 IsInRole(Administrator)：后者是启发式 ——
/// 管理员组在过滤令牌里是"仅拒绝"的 SID，它给出的答案依赖 UAC 的具体配置；
/// TokenElevation 直接回答"我这个令牌有没有被提升"，这正是我们要知道的那一件事。
///
/// 为什么只探测一次：进程的令牌在生命周期内不会变，反复开令牌既慢又没意义。
/// </summary>
internal static class EnginePrivilege
{
    private static bool? _elevated;

    /// <summary>引擎当前是不是以管理员（提升过的）令牌运行。</summary>
    public static bool IsElevated => _elevated ??= Probe();

    /// <summary>给日志用的一句话（不查令牌）。</summary>
    public static string Describe => IsElevated ? "管理员" : "普通用户";

    private static bool Probe()
    {
        if (!ProcessNativeMethods.OpenProcessToken(
                ProcessNativeMethods.GetCurrentProcess(), ProcessNativeMethods.TokenQuery, out IntPtr token))
        {
            // 连自己的令牌都打不开就别声称提权：按"普通权限"处理，最坏结果是子进程跟随引擎（与 0.1.5.1 相同）。
            return false;
        }

        try
        {
            return ProcessNativeMethods.GetTokenInformation(
                       token, ProcessNativeMethods.TokenElevation, out int elevated, sizeof(int), out _)
                   && elevated != 0;
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }

    /// <summary>
    /// 打开**未提权的那一半**（镜像令牌）并复制成一个可用于创建进程的主令牌。
    ///
    /// 失败是正常情况之一（系统关掉 UAC 时压根没有镜像令牌），所以返回说明文字而不是抛异常 ——
    /// 由调用方决定"拒绝启动并报错"的具体措辞。
    /// </summary>
    public static bool TryOpenFilteredToken(out SafeTokenHandle? token, out string reason)
    {
        token = null;
        reason = "";

        if (!IsElevated)
        {
            reason = "引擎本身没有提权，不存在需要降级的前提";
            return false;
        }

        if (!ProcessNativeMethods.OpenProcessToken(
                ProcessNativeMethods.GetCurrentProcess(),
                ProcessNativeMethods.TokenQuery | ProcessNativeMethods.TokenDuplicate,
                out IntPtr own))
        {
            reason = "打不开自己的进程令牌（" + DescribeWin32(Marshal.GetLastWin32Error()) + "）";
            return false;
        }

        try
        {
            if (!ProcessNativeMethods.GetTokenInformation(
                    own, ProcessNativeMethods.TokenLinkedToken, out IntPtr linked, (uint)IntPtr.Size, out _)
                || linked == IntPtr.Zero)
            {
                reason = "系统没有提供未提权的镜像令牌（" + DescribeWin32(Marshal.GetLastWin32Error()) + "）" +
                         "，通常是 UAC 被关掉了";
                return false;
            }

            try
            {
                if (!ProcessNativeMethods.DuplicateTokenEx(linked, ProcessNativeMethods.MaximumAllowed, IntPtr.Zero,
                        ProcessNativeMethods.SecurityImpersonation, ProcessNativeMethods.TokenPrimary, out IntPtr primary)
                    || primary == IntPtr.Zero)
                {
                    reason = "复制镜像令牌失败（" + DescribeWin32(Marshal.GetLastWin32Error()) + "）";
                    return false;
                }

                token = new SafeTokenHandle(primary);
                return true;
            }
            finally
            {
                NativeMethods.CloseHandle(linked);
            }
        }
        finally
        {
            NativeMethods.CloseHandle(own);
        }
    }

    /// <summary>启动日志里的第一条（未提权时返回 null：没什么要说明的）。</summary>
    public static string? StartupLine() => IsElevated
        ? "引擎以管理员身份运行：open_app / powershell 默认把子进程降回普通权限" +
          "（要管理员就在动作里勾选「以管理员身份执行」）"
        : null;

    /// <summary>启动日志里的第二条（提权但拿不到镜像令牌时才返回，属警告）。</summary>
    public static string? StartupProblem()
    {
        if (!IsElevated) return null;
        if (TryOpenFilteredToken(out SafeTokenHandle? token, out string reason))
        {
            token?.Dispose();
            return null;
        }

        return "提权引擎拿不到未提权的镜像令牌（" + reason + "）：" +
               "在动作里显式要求管理员之前，open_app / powershell 会拒绝启动子进程";
    }

    private static string DescribeWin32(int code) =>
        code == 0 ? "错误码 0" : "错误 " + code + "：" + new Win32Exception(code).Message;
}

/// <summary>令牌句柄（CloseHandle 收尾）。</summary>
internal sealed class SafeTokenHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeTokenHandle(IntPtr handle) : base(ownsHandle: true) => SetHandle(handle);

    protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
}
