using System.Runtime.InteropServices;

namespace Kmt.Plugins.WindowTopmost;

/// <summary>
/// 本插件自己的 Win32 互操作（user32 + dwmapi）。
///
/// 为什么插件要自己 P/Invoke：契约里**没有窗口 API** —— 宿主给插件的只有
/// 输文本 / 发按键 / 启动程序 / 写日志（见 docs/PLUGIN-AUTHORING.md 的能力表）。
/// "把某个窗口置顶"这件事天然属于插件自己，这也正是它必须是独立 DLL 的理由：
/// 宿主与契约都不认识 <c>toggle_topmost</c>。
///
/// 只用四个 user32 入口（与 v1 的实现一致）：GetForegroundWindow / GetWindowLong /
/// SetWindowPos / GetWindowRect，另加一个 dwmapi 入口用来拿"可见边界"。
/// </summary>
internal static class WindowNativeApi
{
    /// <summary>GWL_EXSTYLE：扩展样式。**置顶状态就在它的 WS_EX_TOPMOST 位上**。</summary>
    internal const int GwlExStyle = -20;

    /// <summary>WS_EX_TOPMOST：窗口是否"始终置顶"。</summary>
    internal const int WsExTopmost = 0x00000008;

    private static readonly nint HwndTopMost = new(-1);
    private static readonly nint HwndNoTopMost = new(-2);

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoZOrder = 0x0004;

    /// <summary>DWMWA_EXTENDED_FRAME_BOUNDS —— 窗口的**可见**边界（不含不可见的缩放边框与投影）。</summary>
    private const int DwmwaExtendedFrameBounds = 9;

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        internal readonly int Width => Right - Left;

        internal readonly int Height => Bottom - Top;

        internal readonly bool IsEmpty => Width <= 0 || Height <= 0;
    }

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    /// <summary>
    /// 读窗口样式位。GWL_EXSTYLE 是 32 位的值，所以用 GetWindowLongW（不需要 ...Ptr 变体）。
    /// 句柄无效时它返回 0 —— 也就是"这个窗口已经没了"，调用方按"没有置顶"处理即可。
    /// </summary>
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowRect", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out WindowRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsIconic(nint hWnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out WindowRect pvAttribute, int cbAttribute);

    /// <summary>DPI_AWARENESS_PER_MONITOR_AWARE —— 只有它才意味着"坐标就是物理像素"。</summary>
    private const int DpiAwarenessPerMonitorAware = 2;

    [DllImport("user32.dll")]
    private static extern nint GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    private static extern int GetAwarenessFromDpiAwarenessContext(nint value);

    /// <summary>
    /// 把窗口摆到指定矩形（物理/虚化坐标由调用方的坐标空间决定），不动 Z 序、不激活。
    /// 用它而不是 WinForms 的 <c>Form.Bounds</c>：Bounds 会经过 WinForms 的自动缩放换算，
    /// 在非 96 DPI 的机器上会引入误差（实测：边框偏移、缩放时对不上）。
    /// </summary>
    internal static bool TryMoveWindow(nint hWnd, int x, int y, int width, int height) =>
        SetWindowPos(hWnd, 0, x, y, width, height, SwpNoZOrder | SwpNoActivate);

    /// <summary>
    /// 窗口**真实**是否置顶。切换的判据只认它，不认"我们上次做过什么" ——
    /// 引擎重启后进程里没有任何记忆，可这条宏照样正确。
    /// </summary>
    internal static bool IsTopmost(nint hWnd) => (GetWindowLong(hWnd, GwlExStyle) & WsExTopmost) != 0;

    /// <summary>
    /// 置顶 / 取消置顶：只改 Z 序，不动位置与大小，也不激活窗口
    /// （SWP_NOACTIVATE：动作是按键触发的，焦点不该因此跳一下）。
    ///
    /// 返回 false 表示系统拒绝了这次调用 —— 提权窗口最常见（普通权限进程改不动管理员进程的窗口，
    /// 这就是 UIPI）。**不重试**：失败就是失败，重试只会把"提权窗口动不了"变成"日志被刷屏"。
    /// </summary>
    internal static bool TrySetTopmost(nint hWnd, bool topmost, out int error)
    {
        bool ok = SetWindowPos(hWnd, topmost ? HwndTopMost : HwndNoTopMost,
            0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);

        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    /// <summary>
    /// 窗口的可见边界：优先 DWM 的"扩展边界"，它才是使用者在屏幕上看到的那一圈。
    /// 直接用 GetWindowRect 会带上不可见的缩放边框（Win10 起左右各几个像素）与投影 ——
    /// 画出来的边框会比窗口大一圈、贴不齐。
    ///
    /// **但这里有一个实测踩到的坑（使用者 200% 缩放机器上"边框偏移、缩放对不上"的根因）**：
    /// DWM 返回的是**物理像素**，而一个 **DPI 不感知**的进程拿到的窗口坐标是**被系统虚化过的**
    /// （200% 缩放时只有物理值的一半）。两者混用，画出来的边框就会跑偏，而且目标窗口一变大，
    /// 偏差按比例放大 —— 看起来就是"不跟随缩放"。
    /// 所以坐标空间必须配套：进程是 per-monitor 感知时用 DWM 边界，否则用 GetWindowRect
    /// （它和"我们自己摆窗口"用的是同一个虚化空间，两边一致才对齐）。
    /// </summary>
    internal static bool TryGetVisibleBounds(nint hWnd, out WindowRect bounds)
    {
        if (UsesPhysicalPixels)
        {
            // 非 DWM 窗口（老程序、部分游戏）上这个调用会失败：那时退回 GetWindowRect，总比不画好。
            if (DwmGetWindowAttribute(hWnd, DwmwaExtendedFrameBounds, out bounds,
                    Marshal.SizeOf<WindowRect>()) == 0 && !bounds.IsEmpty)
            {
                return true;
            }
        }

        // 注意：DpiUnaware 时**绝不能**走 DWM 分支 —— 那条路必然错位。
        return GetWindowRect(hWnd, out bounds) && !bounds.IsEmpty;
    }

    /// <summary>
    /// 本进程的坐标是不是物理像素（＝per-monitor DPI 感知）。判不出来时按 false 处理：
    /// 那会走 GetWindowRect，与"我们自己摆窗口"的坐标空间一致 —— 宁可少一点"可见边界"的精度，
    /// 也不要错位。
    /// </summary>
    internal static bool UsesPhysicalPixels { get; private set; } = DetectPhysicalPixels();

    private static bool DetectPhysicalPixels()
    {
        try
        {
            // Win10 1607+：问当前线程的 DPI 感知上下文，再问它的语义。
            nint context = GetThreadDpiAwarenessContext();
            if (context == 0) return false;

            return GetAwarenessFromDpiAwarenessContext(context) == DpiAwarenessPerMonitorAware;
        }
        catch (Exception)
        {
            // 老系统上没有这两个入口：按"非物理像素"处理（更保守，见上）。
            return false;
        }
    }
}
