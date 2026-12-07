using System.Runtime.InteropServices;

namespace Kmt.Infrastructure.Interop;

/// <summary>
/// Win32 互操作声明。只保留 M1 真正需要的那部分：
/// 低级键盘钩子、Raw Input 存活探测、隐藏窗口与消息循环、按键物理状态查询、输入注入。
/// </summary>
internal static class NativeMethods
{
    internal const int WhKeyboardLl = 13;

    internal const int WmKeyDown = 0x0100;
    internal const int WmKeyUp = 0x0101;
    internal const int WmSysKeyDown = 0x0104;
    internal const int WmSysKeyUp = 0x0105;

    internal const uint LlkhfExtended = 0x01;
    internal const uint LlkhfLowerIlInjected = 0x02;
    internal const uint LlkhfInjected = 0x10;

    internal const uint WmInput = 0x00FF;
    internal const uint WmTimer = 0x0113;
    internal const uint WmDestroy = 0x0002;
    internal const uint WmClose = 0x0010;
    internal const uint WmPowerBroadcast = 0x0218;
    internal const uint WmApp = 0x8000;
    internal const uint WmQuit = 0x0012;

    /// <summary>睡眠/休眠恢复（自动恢复）。</summary>
    internal const int PbtApmResumeAutomatic = 0x0212;

    /// <summary>睡眠/休眠恢复（用户触发）。</summary>
    internal const int PbtApmResumeSuspend = 0x0217;

    /// <summary>自定义：请求在输入线程上重装钩子。</summary>
    internal const uint WmAppReinstallHook = WmApp + 1;

    /// <summary>自定义（仅验收测试用）：卸载钩子且不重装，模拟被系统静默摘除。</summary>
    internal const uint WmAppSimulateHookDrop = WmApp + 2;

    /// <summary>自定义（仅验收测试用）：让输入线程抛一次异常，验证"异常后重建"（S3）。</summary>
    internal const uint WmAppSimulateThreadFault = WmApp + 3;

    /// <summary>自定义：有回放待办，请在当前钩子回调返回之后注入（L1，0.2.0）。</summary>
    internal const uint WmAppReplayKeys = WmApp + 4;

    internal const uint RidInput = 0x10000003;
    internal const uint RimTypeKeyboard = 1;
    internal const uint RidevInputSink = 0x00000100;
    internal const ushort HidUsagePageGeneric = 0x01;
    internal const ushort HidUsageKeyboard = 0x06;

    internal const int SwpNoMove = 0x0002;
    internal const int SwpNoSize = 0x0001;

    internal delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    internal delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    internal struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WndClassEx
    {
        public uint CbSize;
        public uint Style;
        public IntPtr LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public IntPtr HInstance;
        public IntPtr HIcon;
        public IntPtr HCursor;
        public IntPtr HbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? LpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string LpszClassName;
        public IntPtr HIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    /// <summary>
    /// RAWKEYBOARD：紧跟 <see cref="RawInputHeader"/> 之后。
    /// 判读"钩子没看到的那几个 Raw 事件到底是什么"就靠这里的 VKey / ScanCode / Message / ExtraInformation。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RawKeyboard
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    internal static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentThreadId();

    // ---- 输入桌面探测（锁屏 / UAC 安全桌面 / 会话切换的识别依据）----
    //
    // 为什么需要它：那三种情况下 Windows **不会**把输入送给普通桌面的低级钩子，
    // 于是"钩子没看见按键"根本不构成"钩子已死"的证据。真机实测（2026-09-23 复盘，6 天 5 次触发）
    // 其中两次就发生在锁屏与桌面切换期间，看门狗据此误重装并弹了"钩子被摘除"的提示。

    /// <summary>打开当前**输入桌面**。安全桌面（锁屏/UAC）期间通常打不开，或名字不是我们的。</summary>
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool CloseDesktop(IntPtr hDesktop);

    /// <summary>取某个线程所在的桌面（我们的输入线程就在自己的桌面上）。</summary>
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr GetThreadDesktop(uint dwThreadId);

    /// <summary>取桌面对象的名字（UOI_NAME = 2）。</summary>
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, char[] pvInfo, uint nLength, out uint lpnLengthNeeded);

    /// <summary>取系统指标（<c>SM_REMOTESESSION</c> = 0x1000：本会话是不是远程桌面）。</summary>
    [DllImport("user32.dll")]
    internal static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    internal static extern IntPtr DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    internal static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string? lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIdEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool KillTimer(IntPtr hWnd, IntPtr uIdEvent);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RegisterRawInputDevices(RawInputDevice[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

    // ---- 前台窗口与进程（M2b：应用套自动切换的输入） ----

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    internal const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, System.Text.StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr hObject);

    // ---- 输入注入（压测与自检用；正式动作在 M3 由插件使用） ----

    internal const uint InputKeyboard = 1;
    internal const uint KeyeventfKeyUp = 0x0002;
    internal const uint KeyeventfExtendedKey = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    /// <summary>
    /// INPUT 的联合体。必须包含最大的成员（MOUSEINPUT）才能让结构体尺寸与 Win32 一致：
    /// x64 下 sizeof(INPUT) == 40，若只放 KEYBDINPUT 会得到 32，SendInput 会返回错误码 87。
    /// </summary>
    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HardwareInput
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    // ---- 控制台事件（0.2.0 S8）----
    // 关掉控制台窗口既不会触发 Console.CancelKeyPress，也不会给 ProcessExit 足够预算；
    // 只有 SetConsoleCtrlHandler 能拿到 CTRL_CLOSE_EVENT，从而来得及把这一场会话落账。

    internal const uint CtrlCEvent = 0;
    internal const uint CtrlBreakEvent = 1;
    internal const uint CtrlCloseEvent = 2;
    internal const uint CtrlLogoffEvent = 5;
    internal const uint CtrlShutdownEvent = 6;

    internal delegate bool ConsoleCtrlHandlerRoutine(uint ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandlerRoutine? handler, bool add);
}
