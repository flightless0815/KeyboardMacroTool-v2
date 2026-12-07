using Kmt.Core.Keys;
using Kmt.Core.Triggers;

namespace Kmt.Core.Tests;

internal static class HotkeyParserTests
{
    private static TriggerSpec ParseAll(string text, bool partial = true, bool swallow = false)
    {
        Assert.True(HotkeyParser.TryParse(text, TriggerMode.All, partial, swallow, 3000, out var spec, out string? error),
            $"「{text}」应能解析为全按触发（{error}）");
        return spec!;
    }

    private static TriggerSpec ParseSequence(string text, bool swallow = false, int timeoutMs = 3000)
    {
        Assert.True(HotkeyParser.TryParse(text, TriggerMode.Sequence, false, swallow, timeoutMs, out var spec, out string? error),
            $"「{text}」应能解析为顺序触发（{error}）");
        return spec!;
    }

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("解析：全按触发的键集合", () =>
        {
            var spec = ParseAll("ctrl+alt+t");
            Assert.Equal(TriggerMode.All, spec.Mode, "模式");
            Assert.Equal(3, spec.RequiredKeys.Length, "键数量");
            Assert.True(spec.RequiredKeys.Contains(KeyCatalog.VkControl), "含 ctrl");
            Assert.True(spec.RequiredKeys.Contains(KeyCatalog.VkMenu), "含 alt");
            Assert.True(spec.RequiredKeys.Contains(0x54), "含 t");
            Assert.True(spec.IsUsable, "可用");
            Assert.Equal(0, spec.Steps.Length, "全按模式没有步骤键");
        });

        yield return new TestCase("解析：顺序触发分离保持键与步骤键，保留顺序与重复", () =>
        {
            var spec = ParseSequence("ctrl+shift+m+a+n");
            Assert.SequenceEqual(new[] { KeyCatalog.VkControl, KeyCatalog.VkShift }, spec.HeldKeys, "保持键");
            Assert.SequenceEqual(new[] { 0x4D, 0x41, 0x4E }, spec.Steps, "步骤键按顺序");

            var repeat = ParseSequence("ctrl+a+a");
            Assert.SequenceEqual(new[] { KeyCatalog.VkControl }, repeat.HeldKeys, "保持键去重");
            Assert.SequenceEqual(new[] { 0x41, 0x41 }, repeat.Steps, "步骤键允许重复且不去重");
        });

        yield return new TestCase("解析：顺序触发必须有普通键步骤", () =>
        {
            Assert.False(HotkeyParser.TryParse("ctrl+shift", TriggerMode.Sequence, false, false, 3000, out _, out string? error),
                "只有修饰键的顺序热键应被拒绝");
            Assert.True(error is not null && error.Contains("普通键"), $"错误信息应说明原因，实际：{error}");
        });

        yield return new TestCase("解析：无法识别的按键会报错并给出标识", () =>
        {
            Assert.False(HotkeyParser.TryParse("ctrl+bogus", TriggerMode.All, true, false, 3000, out _, out string? error),
                "未知标识应失败");
            Assert.True(error is not null && error.Contains("bogus"), $"错误信息应包含原始标识，实际：{error}");
        });

        yield return new TestCase("解析：空热键被拒绝", () =>
        {
            Assert.False(HotkeyParser.TryParse("", TriggerMode.All, true, false, 3000, out _, out _), "空字符串");
            Assert.False(HotkeyParser.TryParse("   ", TriggerMode.All, true, false, 3000, out _, out _), "纯空白");
            Assert.False(HotkeyParser.TryParse(null, TriggerMode.All, true, false, 3000, out _, out _), "null");
        });

        yield return new TestCase("解析：容忍全角冒号与空格", () =>
        {
            var spec = ParseAll("ctrl\uff1aalt\uff1at");
            Assert.Equal(3, spec.RequiredKeys.Length, "全角冒号被当作分隔符");
            var spaced = ParseAll(" ctrl + alt + t ");
            Assert.Equal(3, spaced.RequiredKeys.Length, "忽略空格");
        });

        yield return new TestCase("解析：重复键在全按模式下只计一次", () =>
        {
            var spec = ParseAll("ctrl+ctrl+a");
            Assert.Equal(2, spec.RequiredKeys.Length, "重复的 ctrl 被去重");
        });

        yield return new TestCase("解析：吞键标志传到触发条件", () =>
        {
            Assert.True(ParseAll("ctrl+alt+t", swallow: true).SwallowTriggerKey, "全按模式吞键标志");
            Assert.True(ParseSequence("ctrl+m", swallow: true).SwallowTriggerKey, "顺序模式吞键标志");
        });

        yield return new TestCase("解析：顺序超时使用默认值且可覆盖", () =>
        {
            Assert.Equal(TriggerSpec.DefaultSequenceTimeoutMs, ParseSequence("ctrl+m").SequenceTimeoutMs, "默认超时");
            Assert.Equal(1500, ParseSequence("ctrl+m", timeoutMs: 1500).SequenceTimeoutMs, "自定义超时");
            Assert.Equal(TriggerSpec.DefaultSequenceTimeoutMs, ParseSequence("ctrl+m", timeoutMs: 0).SequenceTimeoutMs, "非正数回落为默认");
        });

        yield return new TestCase("格式化：修饰键排在前面", () =>
        {
            Assert.Equal("ctrl+a", TriggerSpec.FormatKeys(new[] { 0x41, KeyCatalog.VkControl }), "修饰键优先");
            Assert.Equal("ctrl+shift+a", TriggerSpec.FormatKeys(new[] { 0x41, KeyCatalog.VkShift, KeyCatalog.VkControl }), "多个修饰键");
            Assert.Equal("copilot+a", TriggerSpec.FormatKeys(new[] { 0x41, KeyCatalog.VkF23 }), "Copilot 视作修饰键");
        });
    }
}
