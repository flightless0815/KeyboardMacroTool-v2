namespace Kmt.Core.Keys;

/// <summary>
/// 把低级键盘钩子上报的原始信息（虚拟键码 + 扫描码 + 扩展标志）映射成"按侧区分"的键码。
/// 
/// 为什么需要它：低级钩子里左右 Ctrl / Shift / Alt 上报的虚拟键码是同一个通用键
/// （VK_CONTROL / VK_SHIFT / VK_MENU），只有扫描码或扩展标志能区分左右。
/// 旧实现只在 Alt 上做了这件事（用扩展标志），导致 <c>Lshift</c>/<c>Rshift</c> 这类配置
/// 实际无法精确匹配。这里是纯函数，可被单测覆盖。
/// </summary>
public static class HookKeyMapper
{
    /// <summary>右 Shift 的扫描码。</summary>
    private const uint ScanCodeRightShift = 0x36;

    /// <summary>扩展键标志（KBDLLHOOKSTRUCT.flags 的 LLKHF_EXTENDED）。</summary>
    public const uint FlagExtended = 0x01;

    /// <summary>注入事件标志（LLKHF_INJECTED）。</summary>
    public const uint FlagInjected = 0x10;

    /// <summary>低完整性级别注入标志（LLKHF_LOWER_IL_INJECTED）。</summary>
    public const uint FlagLowerIlInjected = 0x02;

    public static int FromRaw(int virtualKey, uint scanCode, uint flags)
    {
        bool extended = (flags & FlagExtended) != 0;

        return virtualKey switch
        {
            KeyCatalog.VkControl => extended ? KeyCatalog.VkRControl : KeyCatalog.VkLControl,
            KeyCatalog.VkShift => scanCode == ScanCodeRightShift ? KeyCatalog.VkRShift : KeyCatalog.VkLShift,
            KeyCatalog.VkMenu => extended ? KeyCatalog.VkRMenu : KeyCatalog.VkLMenu,
            _ => virtualKey,
        };
    }

    /// <summary>是否由本进程之外的注入产生（默认应忽略，避免自触发与工具间互相触发）。</summary>
    public static bool IsInjected(uint flags) =>
        (flags & (FlagInjected | FlagLowerIlInjected)) != 0;
}
