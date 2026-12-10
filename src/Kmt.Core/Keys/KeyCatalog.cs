namespace Kmt.Core.Keys;

/// <summary>
/// 虚拟键目录：文本标识 ↔ 虚拟键码的双向翻译，以及左右修饰键的匹配语义。
/// 这是从旧实现平移过来、但被彻底隔离成纯函数的部分（旧版这部分与窗体焊死，无法单测）。
/// </summary>
public static class KeyCatalog
{
    public const int MaxVirtualKey = 255;

    /// <summary>通用修饰键：匹配任意一侧。</summary>
    public const int VkShift = 0x10;
    public const int VkControl = 0x11;
    public const int VkMenu = 0x12;

    /// <summary>左右区分的修饰键。</summary>
    public const int VkLShift = 0xA0;
    public const int VkRShift = 0xA1;
    public const int VkLControl = 0xA2;
    public const int VkRControl = 0xA3;
    public const int VkLMenu = 0xA4;
    public const int VkRMenu = 0xA5;

    public const int VkLWin = 0x5B;
    public const int VkRWin = 0x5C;

    /// <summary>Copilot 键在低级钩子里上报为 F23。</summary>
    public const int VkF23 = 0x86;

    public const int VkF1 = 0x70;
    public const int VkF24 = 0x87;
    public const int VkA = 0x41;
    public const int VkZ = 0x5A;
    public const int VkD0 = 0x30;
    public const int VkD9 = 0x39;

    private static readonly Dictionary<string, int> Tokens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = VkControl,
        ["control"] = VkControl,
        ["shift"] = VkShift,
        ["lctrl"] = VkLControl,
        ["leftctrl"] = VkLControl,
        ["leftcontrol"] = VkLControl,
        ["rctrl"] = VkRControl,
        ["rightctrl"] = VkRControl,
        ["rightcontrol"] = VkRControl,
        ["lshift"] = VkLShift,
        ["leftshift"] = VkLShift,
        ["rshift"] = VkRShift,
        ["rightshift"] = VkRShift,
        ["alt"] = VkMenu,
        ["lalt"] = VkLMenu,
        ["leftalt"] = VkLMenu,
        ["ralt"] = VkRMenu,
        ["rightalt"] = VkRMenu,
        ["slt"] = VkMenu,
        ["win"] = VkLWin,
        ["windows"] = VkLWin,
        ["cmd"] = VkLWin,
        ["capslock"] = 0x14,
        ["caps"] = 0x14,
        ["copilot"] = VkF23,
        ["enter"] = 0x0D,
        ["return"] = 0x0D,
        ["esc"] = 0x1B,
        ["escape"] = 0x1B,
        ["space"] = 0x20,
        ["tab"] = 0x09,
        ["backspace"] = 0x08,
        ["delete"] = 0x2E,
        ["del"] = 0x2E,
        ["insert"] = 0x2D,
        ["ins"] = 0x2D,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pgup"] = 0x21,
        ["pageup"] = 0x21,
        ["pgdn"] = 0x22,
        ["pagedown"] = 0x22,
        ["left"] = 0x25,
        ["right"] = 0x27,
        ["up"] = 0x26,
        ["down"] = 0x28,
        ["pause"] = 0x13,
        ["break"] = 0x13,
        ["printscreen"] = 0x2C,
        ["scrolllock"] = 0x91,
        ["numlock"] = 0x90,
        ["apps"] = 0x5D,
    };

    /// <summary>全部已命名标识（用于帮助文本与界面提示）。</summary>
    public static IReadOnlyCollection<string> NamedTokens => Tokens.Keys;

    /// <summary>
    /// 解析单个文本标识为虚拟键码。大小写不敏感；支持 k、0-9、f1-f24、vkNNN 与全部命名按键。
    /// </summary>
    public static bool TryParseToken(string token, out int virtualKey)
    {
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(token)) return false;

        token = token.Trim();
        if (Tokens.TryGetValue(token, out virtualKey)) return true;

        if (token.Length == 1)
        {
            char c = token[0];
            if (c >= 'a' && c <= 'z') { virtualKey = VkA + (c - 'a'); return true; }
            if (c >= 'A' && c <= 'Z') { virtualKey = VkA + (c - 'A'); return true; }
            if (c >= '0' && c <= '9') { virtualKey = VkD0 + (c - '0'); return true; }
            return false;
        }

        if ((token[0] == 'f' || token[0] == 'F') && int.TryParse(token.AsSpan(1), out int fn))
        {
            if (fn >= 1 && fn <= 24) { virtualKey = VkF1 + (fn - 1); return true; }
            return false;
        }

        if (token.StartsWith("vk", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(token.AsSpan(2), out int vk))
        {
            if (vk is >= 0 and <= MaxVirtualKey) { virtualKey = vk; return true; }
        }

        return false;
    }

    /// <summary>把虚拟键码格式化为规范文本（区分左右时使用大写 L/R 前缀）。</summary>
    public static string Format(int virtualKey) => virtualKey switch
    {
        VkLControl => "Lctrl",
        VkRControl => "Rctrl",
        VkLShift => "Lshift",
        VkRShift => "Rshift",
        VkControl => "ctrl",
        VkShift => "shift",
        VkLMenu => "Lalt",
        VkRMenu => "Ralt",
        VkMenu => "alt",
        VkLWin => "win",
        VkRWin => "win",
        VkF23 => "copilot",
        0x0D => "enter",
        0x1B => "esc",
        0x20 => "space",
        0x09 => "tab",
        0x08 => "backspace",
        0x2E => "delete",
        0x2D => "insert",
        0x24 => "home",
        0x23 => "end",
        0x21 => "pageup",
        0x22 => "pagedown",
        0x25 => "left",
        0x27 => "right",
        0x26 => "up",
        0x28 => "down",
        0x13 => "pause",
        0x14 => "capslock",
        >= VkF1 and <= VkF24 => "f" + (virtualKey - VkF1 + 1),
        >= VkA and <= VkZ => ((char)('a' + virtualKey - VkA)).ToString(),
        >= VkD0 and <= VkD9 => ((char)('0' + virtualKey - VkD0)).ToString(),
        _ => "vk" + virtualKey,
    };

    /// <summary>是否为修饰键（含 Copilot/F23 —— 旧版把它当作修饰键参与“保持按下”语义）。</summary>
    public static bool IsModifier(int virtualKey) => IsPlainModifier(virtualKey) || virtualKey == VkF23;

    /// <summary>
    /// 是否为"具体键"：配置里按修饰键参与组合，但 Windows 会为它执行自己的功能
    /// （目前只有 Copilot/F23 —— 系统拿它开 Copilot/搜索）。
    ///
    /// 为什么单列一条：**全按宏**（例如 `copilot+o`）在这个键按下的那一刻就得把它扣住，
    /// 否则系统原生面板先弹出来，组合键还没按完副产物已经出现（2026-09-23 修，
    /// 以前 leader 抢占只认顺序宏）。普通修饰键（Ctrl/Alt/Shift/Win）绝不能这样处理 ——
    /// 它们单独按下必须放行，否则 Win+E、Ctrl+C 这类日常操作会被宏系统吃掉。
    /// </summary>
    public static bool IsConcreteKey(int virtualKey) => virtualKey == VkF23;

    /// <summary>
    /// 是否为 Windows 自己认的"普通修饰键"（Ctrl / Shift / Alt / Win）。
    ///
    /// 为什么要和 <see cref="IsModifier"/> 分开：Copilot(F23) 在配置里按修饰键参与"保持按下"语义，
    /// 但它**单独按下没有任何系统含义**，所以可以安全地当作序列宏 leader 里的"具体键"被抢占；
    /// 而 Ctrl/Shift/Alt/Win 单独按下必须放行 —— 否则 Win+E、Ctrl+C 这类日常操作会被宏系统吃掉。
    /// </summary>
    public static bool IsPlainModifier(int virtualKey) => virtualKey is
        VkControl or VkLControl or VkRControl or
        VkShift or VkLShift or VkRShift or
        VkMenu or VkLMenu or VkRMenu or
        VkLWin or VkRWin;

    /// <summary>
    /// 必需键与实际按键是否匹配。
    ///
    /// 0.2.1（使用者要求）：
    ///   · 通用修饰键（<c>ctrl</c> / <c>alt</c> / <c>shift</c>）匹配任意一侧 —— 一直如此；
    ///   · **带左右标记的 Ctrl / Alt 现在两侧互通**（写 <c>Lctrl</c> 用右 Ctrl 也能触发，反之亦然）；
    ///   · **Shift 仍区分左右**（"按右 Shift 不触发要求左 Shift 的序列"这条行为有用例钉住，未放开）；
    ///   · Win 视左右为同一个键（旧行为）。
    /// </summary>
    public static bool Matches(int required, int actual)
    {
        if (required == actual) return true;

        return required switch
        {
            // Ctrl 家族：写 L / R / 不写，三者一律接受两侧
            VkControl or VkLControl or VkRControl => actual is VkControl or VkLControl or VkRControl,

            // Alt 家族：同上
            VkMenu or VkLMenu or VkRMenu => actual is VkMenu or VkLMenu or VkRMenu,

            // Shift：通用写法接受两侧；带标记的仍按标记（保持既有语义，有用例覆盖）
            VkShift => actual is VkLShift or VkRShift,

            VkLWin => actual == VkRWin,
            VkRWin => actual == VkLWin,
            _ => false,
        };
    }

    /// <summary>
    /// 旧版把 RWin 归一化为 LWin；这里保留函数以兼容迁移期的比较，但不改写键码本身。
    /// </summary>
    public static int Normalize(int virtualKey) => virtualKey == VkRWin ? VkLWin : virtualKey;
}
