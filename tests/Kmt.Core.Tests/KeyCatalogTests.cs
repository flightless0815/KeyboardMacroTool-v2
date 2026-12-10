using Kmt.Core.Keys;
using Kmt.Core.Triggers;

namespace Kmt.Core.Tests;

internal static class KeyCatalogTests
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("按键目录：命名标识解析（大小写不敏感、左右区分、别名）", () =>
        {
            Assert.True(KeyCatalog.TryParseToken("ctrl", out int ctrl) && ctrl == KeyCatalog.VkControl, "ctrl → 通用 Control");
            Assert.True(KeyCatalog.TryParseToken("Lctrl", out int lctrl) && lctrl == KeyCatalog.VkLControl, "Lctrl → 左 Control");
            Assert.True(KeyCatalog.TryParseToken("RCTRL", out int rctrl) && rctrl == KeyCatalog.VkRControl, "RCTRL 大小写不敏感");
            Assert.True(KeyCatalog.TryParseToken("leftalt", out int lalt) && lalt == KeyCatalog.VkLMenu, "leftalt → 左 Alt");
            Assert.True(KeyCatalog.TryParseToken("windows", out int win) && win == KeyCatalog.VkLWin, "windows → LWin");
            Assert.True(KeyCatalog.TryParseToken("copilot", out int copilot) && copilot == KeyCatalog.VkF23, "copilot → F23");
            Assert.True(KeyCatalog.TryParseToken("caps", out int caps) && caps == 0x14, "caps → CapsLock");
        });

        yield return new TestCase("按键目录：单字符、功能键与 vkNNN", () =>
        {
            Assert.True(KeyCatalog.TryParseToken("a", out int a) && a == KeyCatalog.VkA, "a → VK_A");
            Assert.True(KeyCatalog.TryParseToken("Z", out int z) && z == KeyCatalog.VkZ, "Z 大写同样可解析");
            Assert.True(KeyCatalog.TryParseToken("5", out int five) && five == KeyCatalog.VkD0 + 5, "5 → VK_5");
            Assert.True(KeyCatalog.TryParseToken("f12", out int f12) && f12 == KeyCatalog.VkF1 + 11, "f12");
            Assert.True(KeyCatalog.TryParseToken("F24", out int f24) && f24 == KeyCatalog.VkF1 + 23, "F24 上界");
            Assert.False(KeyCatalog.TryParseToken("f25", out _), "f25 超出范围");
            Assert.True(KeyCatalog.TryParseToken("vk123", out int vk) && vk == 123, "vkNNN");
            Assert.False(KeyCatalog.TryParseToken("nosuchkey", out _), "未知标识应失败");
            Assert.False(KeyCatalog.TryParseToken("", out _), "空标识应失败");
        });

        yield return new TestCase("按键目录：格式化回文本", () =>
        {
            Assert.Equal("Lctrl", KeyCatalog.Format(KeyCatalog.VkLControl), "左 Ctrl 用大写 L 前缀");
            Assert.Equal("Rctrl", KeyCatalog.Format(KeyCatalog.VkRControl), "右 Ctrl");
            Assert.Equal("ctrl", KeyCatalog.Format(KeyCatalog.VkControl), "通用 Ctrl");
            Assert.Equal("Lalt", KeyCatalog.Format(KeyCatalog.VkLMenu), "左 Alt");
            Assert.Equal("copilot", KeyCatalog.Format(KeyCatalog.VkF23), "Copilot");
            Assert.Equal("f1", KeyCatalog.Format(KeyCatalog.VkF1), "F1");
            Assert.Equal("a", KeyCatalog.Format(KeyCatalog.VkA), "字母");
            Assert.Equal("0", KeyCatalog.Format(KeyCatalog.VkD0), "数字");
            Assert.Equal("vk153", KeyCatalog.Format(0x99), "未命名键回落为 vkNNN");
        });

        yield return new TestCase("按键目录：通用修饰键匹配任意一侧，具体侧只匹配自己", () =>
        {
            Assert.True(KeyCatalog.Matches(KeyCatalog.VkControl, KeyCatalog.VkLControl), "ctrl 匹配左 Ctrl");
            Assert.True(KeyCatalog.Matches(KeyCatalog.VkControl, KeyCatalog.VkRControl), "ctrl 匹配右 Ctrl");

            // 0.2.1：写了左右的只认自己那一侧（录制出来的就是这种形状）；
            // 只想要"两侧都算"就写不带左右的通用写法。
            Assert.False(KeyCatalog.Matches(KeyCatalog.VkLControl, KeyCatalog.VkRControl), "Lctrl 不匹配右 Ctrl");
            Assert.False(KeyCatalog.Matches(KeyCatalog.VkRControl, KeyCatalog.VkLControl), "Rctrl 不匹配左 Ctrl");
            Assert.False(KeyCatalog.Matches(KeyCatalog.VkLMenu, KeyCatalog.VkRMenu), "Lalt 不匹配右 Alt");
            Assert.False(KeyCatalog.Matches(KeyCatalog.VkRMenu, KeyCatalog.VkLMenu), "Ralt 不匹配左 Alt");

            Assert.True(KeyCatalog.Matches(KeyCatalog.VkShift, KeyCatalog.VkRShift), "shift 匹配右 Shift");
            Assert.False(KeyCatalog.Matches(KeyCatalog.VkLShift, KeyCatalog.VkRShift), "Shift 仍区分左右");
            Assert.True(KeyCatalog.Matches(KeyCatalog.VkLWin, KeyCatalog.VkRWin), "左右 Win 视为同一个键");
            Assert.False(KeyCatalog.Matches(KeyCatalog.VkA, KeyCatalog.VkZ), "普通键不互相匹配");
        });

        yield return new TestCase("按键目录：修饰键判定包含 Copilot", () =>
        {
            Assert.True(KeyCatalog.IsModifier(KeyCatalog.VkControl), "ctrl 是修饰键");
            Assert.True(KeyCatalog.IsModifier(KeyCatalog.VkF23), "Copilot 参与保持按下语义");
            Assert.False(KeyCatalog.IsModifier(KeyCatalog.VkA), "字母不是修饰键");
        });

        yield return new TestCase("钩子映射：用扫描码与扩展标志区分左右 Ctrl/Shift/Alt", () =>
        {
            Assert.Equal(KeyCatalog.VkLControl, HookKeyMapper.FromRaw(KeyCatalog.VkControl, 0x1D, 0), "无扩展标志 → 左 Ctrl");
            Assert.Equal(KeyCatalog.VkRControl, HookKeyMapper.FromRaw(KeyCatalog.VkControl, 0x1D, HookKeyMapper.FlagExtended), "扩展标志 → 右 Ctrl");
            Assert.Equal(KeyCatalog.VkRShift, HookKeyMapper.FromRaw(KeyCatalog.VkShift, 0x36, 0), "扫描码 0x36 → 右 Shift");
            Assert.Equal(KeyCatalog.VkLShift, HookKeyMapper.FromRaw(KeyCatalog.VkShift, 0x2A, 0), "扫描码 0x2A → 左 Shift");
            Assert.Equal(KeyCatalog.VkRMenu, HookKeyMapper.FromRaw(KeyCatalog.VkMenu, 0x38, HookKeyMapper.FlagExtended), "扩展标志 → 右 Alt");
            Assert.Equal(KeyCatalog.VkLMenu, HookKeyMapper.FromRaw(KeyCatalog.VkMenu, 0x38, 0), "无扩展标志 → 左 Alt");
            Assert.Equal(KeyCatalog.VkA, HookKeyMapper.FromRaw(KeyCatalog.VkA, 0x1E, 0), "普通键原样返回");
        });

        yield return new TestCase("钩子映射：注入事件识别", () =>
        {
            Assert.True(HookKeyMapper.IsInjected(HookKeyMapper.FlagInjected), "INJECTED 标志");
            Assert.True(HookKeyMapper.IsInjected(HookKeyMapper.FlagLowerIlInjected), "LOWER_IL_INJECTED 标志");
            Assert.False(HookKeyMapper.IsInjected(0), "普通事件不是注入");
            Assert.False(HookKeyMapper.IsInjected(HookKeyMapper.FlagExtended), "扩展标志不等于注入");
        });
    }
}
