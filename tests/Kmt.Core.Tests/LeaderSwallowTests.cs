using Kmt.Core.Keys;
using Kmt.Core.Model;
using Kmt.Core.Triggers;

namespace Kmt.Core.Tests;

/// <summary>
/// 序列宏的 **leader 抢占**（实机缺陷的回归测试）：
/// 原来只在判定成功那一刻吞掉触发键，于是 leader 组合（win+Lshift+copilot）在按下时原样发给系统 ——
/// 实测日志里就是"按下序列 → SearchHost 弹出 → 宏确实也触发了"，用户的 m、c 被打进那个窗口。
/// </summary>
internal static class LeaderSwallowTests
{
    private const int KeyM = 0x4D;
    private const int KeyC = 0x43;
    private const int KeyA = 0x41;
    private const int KeyB = 0x42;
    private const int KeyT = 0x54;

    private static MacroDefinition Macro(string hotkey, TriggerMode mode, bool blockOriginal = false, bool enabled = true,
        bool partial = false)
    {
        var macro = new MacroDefinition
        {
            Id = hotkey,
            Name = hotkey,
            TriggerText = hotkey,
            TriggerMode = mode,
            PartialMatch = partial,
            BlockOriginal = blockOriginal,
            Enabled = enabled,
            ActionId = "text",
        };

        string? error = macro.Compile();
        Assert.True(error is null, $"「{hotkey}」应能编译（{error}）");
        return macro;
    }

    private static TriggerEngine EngineWith(params MacroDefinition[] macros)
    {
        var engine = new TriggerEngine();
        engine.Reload(macros);
        return engine;
    }

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("leader 抢占：真实配置的 Copilot leader 序列，从按下 Copilot 起全部吞掉", () =>
        {
            var engine = EngineWith(Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence));

            Assert.False(engine.OnKeyDown(KeyCatalog.VkLWin, 0).Swallow, "单独按 win 绝不能被吞（否则 Win+E、开始菜单全废）");
            Assert.False(engine.OnKeyDown(KeyCatalog.VkLShift, 1).Swallow, "普通修饰键单独按下不抢");

            var copilot = engine.OnKeyDown(KeyCatalog.VkF23, 2);
            Assert.True(copilot.Swallow, "Copilot 键一按下就要吞 —— 不吞的话系统已经弹出 Copilot 了");
            Assert.False(copilot.Fired, "这时还没成局，不该触发");

            Assert.True(engine.OnKeyDown(KeyM, 3).Swallow, "leader 已齐：期待的步骤键 m 也要吞（否则它漏进当前窗口）");

            var last = engine.OnKeyDown(KeyC, 4);
            Assert.True(last.Fired, "最后一步触发");
            Assert.True(last.Swallow, "触发键同样吞掉");
        });

        yield return new TestCase("leader 抢占：固件先报 F23 再报 Win/Shift 时同样成立", () =>
        {
            // 硬件把 Copilot 键拆成 win+shift+F23 三个事件，先后顺序由固件决定。
            // 无论哪个先到，F23 都必须被吞 —— 这是"不弹出 Copilot"的唯一保证。
            var engine = EngineWith(Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence));

            var copilot = engine.OnKeyDown(KeyCatalog.VkF23, 0);
            Assert.True(copilot.Swallow, "F23 先到也要吞");

            engine.OnKeyDown(KeyCatalog.VkLWin, 1);
            engine.OnKeyDown(KeyCatalog.VkLShift, 2);
            Assert.True(engine.OnKeyDown(KeyM, 3).Swallow, "leader 凑齐后步骤键继续吞");
            Assert.True(engine.OnKeyDown(KeyC, 4).Fired, "序列照常触发");
        });

        yield return new TestCase("leader 抢占：按下集合里多出别的键就不再抢（说明不是在走这个宏）", () =>
        {
            var engine = EngineWith(Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence));

            engine.OnKeyDown(KeyCatalog.VkLWin, 0);
            engine.OnKeyDown(KeyCatalog.VkLControl, 1);   // ctrl 不在保持键里
            var copilot = engine.OnKeyDown(KeyCatalog.VkF23, 2);

            Assert.False(copilot.Swallow, "多按了 ctrl：这不是用户在走这个宏，Copilot 键要放行");
        });

        yield return new TestCase("leader 抢占：普通修饰键永远不会被抢（Ctrl+C / Win+E 必须照常可用）", () =>
        {
            var engine = EngineWith(
                Macro("ctrl+a+b", TriggerMode.Sequence),
                Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence));

            Assert.False(engine.OnKeyDown(KeyCatalog.VkLWin, 0).Swallow, "win 不抢");
            Assert.False(engine.OnKeyDown(KeyCatalog.VkLControl, 1).Swallow, "ctrl 不抢");
            Assert.False(engine.OnKeyDown(KeyCatalog.VkLMenu, 2).Swallow, "alt 不抢");
            Assert.False(engine.OnKeyDown(KeyT, 3).Swallow, "无关按键不抢（ctrl+alt+t 不受影响）");
        });

        yield return new TestCase("leader 抢占：leader 松开后立刻停止抢占", () =>
        {
            var engine = EngineWith(Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence));

            engine.OnKeyDown(KeyCatalog.VkLWin, 0);
            engine.OnKeyDown(KeyCatalog.VkLShift, 1);
            engine.OnKeyDown(KeyCatalog.VkF23, 2);
            engine.OnKeyUp(KeyCatalog.VkLShift);

            Assert.False(engine.OnKeyDown(KeyM, 4).Swallow, "leader 断了以后，普通按键不该再被吞（键盘还给人）");
        });

        yield return new TestCase("leader 抢占：全按模式的宏不受影响（只在命中时按 blockOriginal 吞）", () =>
        {
            var engine = EngineWith(Macro("ctrl+alt+t", TriggerMode.All, blockOriginal: false));

            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyCatalog.VkLMenu, 1);
            var decision = engine.OnKeyDown(KeyT, 2);

            Assert.True(decision.Fired, "全按宏照常触发");
            Assert.False(decision.Swallow, "blockOriginal=false 时不该吞");
        });

        yield return new TestCase("leader 抢占：停用的宏不抢", () =>
        {
            var engine = EngineWith(Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence, enabled: false));

            engine.OnKeyDown(KeyCatalog.VkLWin, 0);
            Assert.False(engine.OnKeyDown(KeyCatalog.VkF23, 1).Swallow, "宏已停用，Copilot 键放行");
        });

        yield return new TestCase("leader 抢占：保持键已齐时，只有期待的步骤键被吞，乱按的键放行", () =>
        {
            // 宽松（非完全匹配=开）：乱按的键不参与判定、也不会把这条宏作废，
            // 于是这里量到的正好是"吞键规则本身"。
            var engine = EngineWith(Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence, partial: true));

            engine.OnKeyDown(KeyCatalog.VkLWin, 0);
            engine.OnKeyDown(KeyCatalog.VkLShift, 1);
            engine.OnKeyDown(KeyCatalog.VkF23, 2);

            Assert.False(engine.OnKeyDown(KeyA, 3).Swallow, "a 不是这个序列的步骤键，放行");
            Assert.True(engine.OnKeyDown(KeyM, 4).Swallow, "m 是期待的步骤键，吞掉");
            Assert.False(engine.OnKeyDown(KeyB, 5).Swallow, "b 也不是步骤键，放行");
        });

        yield return new TestCase("leader 抢占：严格模式下乱按的键会把这条宏本次作废 —— 之后的步骤键也不再抢", () =>
        {
            // 使用者反馈的语义：严格（非完全匹配=关）时"按了 copilot+j 就该把 MC 过滤掉"。
            // 作废的那条不再吞键：用户已经在打别的东西了，继续扣住只会帮倒忙。
            var engine = EngineWith(Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence));

            engine.OnKeyDown(KeyCatalog.VkLWin, 0);
            engine.OnKeyDown(KeyCatalog.VkLShift, 1);
            engine.OnKeyDown(KeyCatalog.VkF23, 2);

            Assert.False(engine.OnKeyDown(KeyA, 3).Swallow, "a 不是步骤键，放行");
            Assert.False(engine.OnKeyDown(KeyM, 4).Swallow, "这条宏已经作废，m 不再是「期待的步骤键」");
        });
    }
}
