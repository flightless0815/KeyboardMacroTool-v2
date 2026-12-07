using System.Runtime.InteropServices;
using Kmt.Core.Keys;
using Kmt.Infrastructure.Interop;

namespace Kmt.Infrastructure.Input;

/// <summary>
/// 输入注入：M1 用于压测（合成按键）与自检，M3 起供文本/按键映射等动作复用。
/// 注入的事件带签名标记，便于把"自己发出的"与"外部注入的"区分开。
/// </summary>
public static class InputInjector
{
    /// <summary>写在 dwExtraInfo 里的签名，用于识别本工具注入的事件。</summary>
    public const ulong Signature = 0x4B4D_5400_0000_0001; // "KMT"

    public static void KeyDown(int virtualKey) => Send(virtualKey, up: false);

    public static void KeyUp(int virtualKey) => Send(virtualKey, up: true);

    /// <summary>按下并松开一个键。</summary>
    public static void Tap(int virtualKey, int holdMs = 20)
    {
        KeyDown(virtualKey);
        Thread.Sleep(holdMs);
        KeyUp(virtualKey);
    }

    /// <summary>同时按下多个键再一起松开（模拟组合键）。</summary>
    public static void Chord(IReadOnlyList<int> virtualKeys, int holdMs = 20)
    {
        foreach (int key in virtualKeys) KeyDown(key);
        Thread.Sleep(holdMs);
        for (int i = virtualKeys.Count - 1; i >= 0; i--) KeyUp(virtualKeys[i]);
    }

    /// <summary>依次按下多个键（模拟顺序触发），每个键之间保留间隔。</summary>
    public static void Sequence(IReadOnlyList<int> virtualKeys, int gapMs = 30)
    {
        foreach (int key in virtualKeys)
        {
            KeyDown(key);
            Thread.Sleep(gapMs);
            KeyUp(key);
            Thread.Sleep(gapMs);
        }
    }

    /// <summary>
    /// 模拟"顺序按下触发"：先按住全部保持键（通常是修饰键），再依次敲击步骤键，最后逆序松开保持键。
    /// 这是使用者真实配置里的热键形态（例如 win+Lshift+copilot+m+c）——
    /// 把所有键同时按下是驱动不了这类热键的。
    /// </summary>
    public static void HoldAndType(IReadOnlyList<int> heldKeys, IReadOnlyList<int> stepKeys, int holdMs = 15, int gapMs = 30)
    {
        foreach (int key in heldKeys) KeyDown(key);
        Thread.Sleep(gapMs);

        foreach (int key in stepKeys)
        {
            KeyDown(key);
            Thread.Sleep(holdMs);
            KeyUp(key);
            Thread.Sleep(gapMs);
        }

        for (int i = heldKeys.Count - 1; i >= 0; i--) KeyUp(heldKeys[i]);
        Thread.Sleep(gapMs);
    }

    /// <summary>以 Unicode 方式输入文本（不占用剪贴板）。</summary>
    public static void TypeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        var inputs = new NativeMethods.Input[text.Length * 2];
        for (int i = 0; i < text.Length; i++)
        {
            inputs[i * 2] = UnicodeInput(text[i], up: false);
            inputs[i * 2 + 1] = UnicodeInput(text[i], up: true);
        }

        SendRaw(inputs);
    }

    private static void Send(int virtualKey, bool up)
    {
        uint flags = up ? NativeMethods.KeyeventfKeyUp : 0;
        if (IsExtended(virtualKey)) flags |= NativeMethods.KeyeventfExtendedKey;

        var inputs = new[]
        {
            new NativeMethods.Input
            {
                Type = NativeMethods.InputKeyboard,
                Data = new NativeMethods.InputUnion
                {
                    Keyboard = new NativeMethods.KeyboardInput
                    {
                        VirtualKey = (ushort)virtualKey,
                        ScanCode = 0,
                        Flags = flags,
                        Time = 0,
                        ExtraInfo = new IntPtr(unchecked((long)Signature)),
                    },
                },
            },
        };

        SendRaw(inputs);
    }

    private static NativeMethods.Input UnicodeInput(char ch, bool up)
    {
        const uint keyeventfUnicode = 0x0004;
        return new NativeMethods.Input
        {
            Type = NativeMethods.InputKeyboard,
            Data = new NativeMethods.InputUnion
            {
                Keyboard = new NativeMethods.KeyboardInput
                {
                    VirtualKey = 0,
                    ScanCode = ch,
                    Flags = keyeventfUnicode | (up ? NativeMethods.KeyeventfKeyUp : 0),
                    Time = 0,
                    ExtraInfo = new IntPtr(unchecked((long)Signature)),
                },
            },
        };
    }

    private static void SendRaw(NativeMethods.Input[] inputs)
    {
        int size = Marshal.SizeOf<NativeMethods.Input>();
        int expected = IntPtr.Size == 8 ? 40 : 28;
        if (size != expected)
        {
            throw new InvalidOperationException(
                $"INPUT 结构体尺寸异常：{size} 字节（应为 {expected} 字节），SendInput 会拒绝该调用");
        }

        uint sent = NativeMethods.SendInput((uint)inputs.Length, inputs, size);
        if (sent != inputs.Length)
        {
            throw new InvalidOperationException(
                $"SendInput 只发出了 {sent}/{inputs.Length} 个事件，Win32 错误码 {Marshal.GetLastWin32Error()}");
        }
    }

    /// <summary>需要带扩展标志的键（右 Alt/右 Ctrl、方向键、编辑键区等）。</summary>
    private static bool IsExtended(int virtualKey) => virtualKey is
        KeyCatalog.VkRMenu or KeyCatalog.VkRControl or
        0x2D or 0x2E or 0x24 or 0x23 or 0x21 or 0x22 or
        0x25 or 0x27 or 0x26 or 0x28 or 0x5B or 0x5C;
}
