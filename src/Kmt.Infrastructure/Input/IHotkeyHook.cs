using System.Runtime.InteropServices;
using Kmt.Infrastructure.Interop;

namespace Kmt.Infrastructure.Input;

/// <summary>
/// 低级键盘钩子回调：与 <see cref="NativeMethods.LowLevelKeyboardProc"/> 同签名，
/// 但用托管委托暴露给接缝 —— 假钩子可以直接同步调用它，不需要任何 Win32 结构体。
/// </summary>
public delegate IntPtr LowLevelHookCallback(int nCode, IntPtr wParam, IntPtr lParam);

/// <summary>
/// 钩子接缝（0.2.0 层 0 抽出）。
///
/// 为什么需要它：<c>SetWindowsHookEx</c> / <c>CallNextHookEx</c> 原本直接写在
/// <see cref="InputHost"/> 里，而"首装失败"（S2）、"计划内重装 vs 被系统摘除"（S1）、
/// "输入线程异常后重建"（S3）这三类路径都只能在真机上碰运气复现。
/// 抽出接缝后，假钩子可以在单测里精确控制"第几次安装失败""回调在哪个时刻到达"。
///
/// 生产实现见 <see cref="Win32HotkeyHook"/>，行为与 0.1.5 直连 Win32 完全一致。
/// </summary>
public interface IHotkeyHook
{
    /// <summary>当前是否持有有效钩子句柄。</summary>
    bool IsInstalled { get; }

    /// <summary>人类可读的实现标识，只用于日志与用例断言。</summary>
    string Description { get; }

    /// <summary>
    /// 安装钩子（实现必须自己先卸掉旧句柄）。
    /// </summary>
    /// <param name="callback">由 InputHost 提供的回调；实现必须**强引用**它直到卸载。</param>
    /// <returns>0 表示成功；非 0 是 Win32 错误码。</returns>
    int Install(LowLevelHookCallback callback);

    /// <summary>卸载（幂等）。</summary>
    void Uninstall();

    /// <summary>把事件交还给下一个钩子。</summary>
    IntPtr CallNext(int nCode, IntPtr wParam, IntPtr lParam);
}

/// <summary>生产用钩子：直连 Win32，与 0.1.5 的调用序列逐字等价。</summary>
internal sealed class Win32HotkeyHook : IHotkeyHook
{
    private NativeMethods.LowLevelKeyboardProc? _proc;   // 必须持有强引用，否则会被 GC 回收
    private IntPtr _hookId = IntPtr.Zero;

    public bool IsInstalled => _hookId != IntPtr.Zero;

    public string Description => "WH_KEYBOARD_LL";

    public int Install(LowLevelHookCallback callback)
    {
        Uninstall();

        _proc = (nCode, wParam, lParam) => callback(nCode, wParam, lParam);
        _hookId = NativeMethods.SetWindowsHookExW(
            NativeMethods.WhKeyboardLl,
            _proc,
            NativeMethods.GetModuleHandleW(null),
            0);

        return _hookId == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
    }

    public void Uninstall()
    {
        if (_hookId == IntPtr.Zero) return;

        NativeMethods.UnhookWindowsHookEx(_hookId);
        _hookId = IntPtr.Zero;
    }

    public IntPtr CallNext(int nCode, IntPtr wParam, IntPtr lParam)
        => NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
}
