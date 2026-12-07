using Kmt.Core.Keys;
using Kmt.Core.Triggers;

namespace Kmt.Core.Tests;

/// <summary>
/// 「录制热键」用的 composer 单测。
///
/// 关键判据是**往返一致**：录制出来的文本必须能被 <see cref="HotkeyParser"/> 解析回同一组按键 ——
/// 否则用户会遇到"录得好好的、引擎却不认"这种最难查的问题（界面显示正常，配置里却是废字符串）。
/// </summary>
internal static class HotkeyTextTests
{
    private const int KeyT = 0x54;

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("热键文本：修饰键按 ctrl→alt→shift→win 排序，普通键在最后", () =>
        {
            string text = HotkeyText.Compose(new[]
            {
                KeyCatalog.VkF1 + 9,          // f10
                KeyCatalog.VkLMenu,           // alt（左）
                KeyCatalog.VkControl,         // ctrl
                KeyCatalog.VkLShift,          // shift（左）
            });

            Assert.Equal("ctrl+alt+shift+f10", text, "顺序必须固定，否则同一组合会有多种写法");
        });

        yield return new TestCase("热键文本：左右修饰键折叠成通用写法（匹配时对两侧都成立）", () =>
        {
            Assert.Equal("ctrl+a", HotkeyText.Compose(new[] { KeyCatalog.VkLControl, KeyCatalog.VkA }), "左 Ctrl → ctrl");
            Assert.Equal("ctrl+a", HotkeyText.Compose(new[] { KeyCatalog.VkRControl, KeyCatalog.VkA }), "右 Ctrl → ctrl");
            Assert.Equal("alt+shift+f1", HotkeyText.Compose(new[] { KeyCatalog.VkLMenu, KeyCatalog.VkRShift, KeyCatalog.VkF1 }),
                "左右 Alt/Shift 同样折叠");

            // 真要只认左侧，用户可以在文本框里手写 —— 解析器支持，而录制不做这个假设。
            Assert.True(HotkeyParser.TryParse("Lctrl+a", TriggerMode.All, true, false, 3000, out var spec, out _),
                "手写 Lctrl 仍应可解析");
            Assert.SequenceEqual(new[] { KeyCatalog.VkLControl, KeyCatalog.VkA }, spec!.RequiredKeys!,
                "手写的左右区分写法必须原样保留");
        });

        yield return new TestCase("热键文本：顺序触发的普通键保持按下顺序（这决定宏怎么触发）", () =>
        {
            string text = HotkeyText.Compose(new[] { KeyCatalog.VkA, (KeyCatalog.VkA + 1), (KeyCatalog.VkA + 2) });
            Assert.Equal("a+b+c", text, "顺序触发依赖按键先后，绝不能排序");
        });

        yield return new TestCase("热键文本：重复键保留（顺序触发要它；全按触发在解析时天然折叠）", () =>
        {
            Assert.Equal("ctrl+t+t", HotkeyText.Compose(new[] { KeyCatalog.VkLControl, KeyT, KeyT }),
                "录到什么就是什么：copilot+p+n+p 这类顺序宏去掉重复之后就再也触发不了了");

            // 全按触发不会因此出错：同一个键出现多次，解析时折叠成一组键（顺序触发的步骤则保留重复）。
            Assert.True(HotkeyParser.TryParse("ctrl+t+t", TriggerMode.All, partialMatch: true, swallowTriggerKey: false,
                sequenceTimeoutMs: 3000, out TriggerSpec? all, out _), "全按触发也要能解析含重复的文本");
            Assert.Equal(2, all!.RequiredKeys.Length, "全按触发把重复折叠成一组键（ctrl + t）");

            Assert.True(HotkeyParser.TryParse("copilot+p+n+p", TriggerMode.Sequence, partialMatch: true,
                swallowTriggerKey: false, sequenceTimeoutMs: 3000, out TriggerSpec? sequence, out _),
                "顺序触发要能解析");
            Assert.Equal(3, sequence!.Steps.Length, "顺序触发保留重复：p、n、p 是三步");
        });

        yield return new TestCase("热键文本：越界键码被忽略，重复保留", () =>
        {
            string text = HotkeyText.Compose(new[] { KeyCatalog.VkA, KeyCatalog.VkA, 0, 300, (KeyCatalog.VkA + 1) });
            Assert.Equal("a+a+b", text, "非法键码不该出现在文本里；重复按键是使用者的操作，要保留");
        });

        yield return new TestCase("热键文本：只按修饰键会被识别为无效（没有可触发的普通键）", () =>
        {
            Assert.True(HotkeyText.IsModifiersOnly(new[] { KeyCatalog.VkControl, KeyCatalog.VkLMenu }), "只有修饰键应判为无效");
            Assert.False(HotkeyText.IsModifiersOnly(new[] { KeyCatalog.VkControl, KeyCatalog.VkA }), "有普通键就是有效组合");
            Assert.False(HotkeyText.IsModifiersOnly(Array.Empty<int>()), "什么都没按不算组合");
        });

        yield return new TestCase("热键文本：录制结果必须能被解析回同一组按键（往返一致）", () =>
        {
            foreach (int[] keys in new[]
                     {
                         new[] { KeyCatalog.VkControl, KeyCatalog.VkMenu, KeyCatalog.VkF1 + 9 },
                         new[] { KeyCatalog.VkControl, KeyCatalog.VkShift, KeyCatalog.VkA },
                         new[] { KeyCatalog.VkA, (KeyCatalog.VkA + 1) },
                         new[] { KeyCatalog.VkLWin, KeyCatalog.VkD0 },
                     })
            {
                string text = HotkeyText.Compose(keys);
                Assert.True(HotkeyParser.TryParse(text, TriggerMode.All, true, false, 3000, out var spec, out string? error),
                    $"录制出来的「{text}」必须能被解析：{error}");

                Assert.SequenceEqual(keys.OrderBy(k => k), spec!.RequiredKeys!.OrderBy(k => k),
                    $"「{text}」往返后按键集合必须一致");
            }
        });

        yield return new TestCase("热键文本：左右区分的输入往返后落到通用修饰键（折叠是有意的，不是丢失）", () =>
        {
            string text = HotkeyText.Compose(new[] { KeyCatalog.VkLMenu, KeyCatalog.VkF1 });
            Assert.Equal("alt+f1", text, "左 Alt 应折叠成 alt");

            Assert.True(HotkeyParser.TryParse(text, TriggerMode.All, true, false, 3000, out var spec, out _), "应可解析");
            Assert.SequenceEqual(new[] { KeyCatalog.VkMenu, KeyCatalog.VkF1 }, spec!.RequiredKeys!,
                "往返后是通用修饰键（匹配两侧），而不是左 Alt");
        });

        yield return new TestCase("热键文本：空输入得到空串（界面据此提示\"还没录到热键\"）", () =>
        {
            Assert.Equal("", HotkeyText.Compose(Array.Empty<int>()), "没按键就没有文本");
        });
    }
}
