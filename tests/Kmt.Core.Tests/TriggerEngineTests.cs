using Kmt.Core.Keys;
using Kmt.Core.Model;
using Kmt.Core.Triggers;

namespace Kmt.Core.Tests;

internal static class TriggerEngineTests
{
    private const int KeyT = 0x54;
    private const int KeyA = 0x41;
    private const int KeyM = 0x4D;
    private const int KeyN = 0x4E;
    private const int KeyC = 0x43;
    private const int KeyX = 0x58;
    private const int KeyB = 0x42;
    private const int KeyP = 0x50;
    private const int KeyO = 0x4F;

    private static MacroDefinition Macro(
        string hotkey,
        TriggerMode mode = TriggerMode.All,
        bool partial = true,
        bool blockOriginal = false,
        bool enabled = true)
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

    // ---------- 全按宏的 leader 抢占（2026-09-23 修：以前只认顺序宏） ----------

    public static IEnumerable<TestCase> AllModeLeaderCases()
    {
        yield return new TestCase("全按宏：具体键（Copilot）按下时就要抢键，否则系统先弹出它的原生面板", () =>
        {
            // 修之前的形状：`copilot+o` 是全按组合，按下 Copilot 那一刻没人抢键 → 放给系统 →
            // Copilot 面板弹出来；等用户再按 o，宏虽然命中了，但副产物已经出现。
            var engine = EngineWith(Macro("copilot+o", TriggerMode.All));

            TriggerDecision leader = engine.OnKeyDown(KeyCatalog.VkF23, 0);
            Assert.True(leader.LeaderSwallow, "全按宏里的 Copilot 按下时必须请求扣住");

            TriggerDecision completed = engine.OnKeyDown(KeyO, 1);
            Assert.True(completed.Fired, "补上第二个键就该命中");
            // 最后一个键吞不吞，由宏自己的「吞掉触发键」决定（与既有口径一致，本次没改）：
            // 这里没配，所以放行 —— 被扣住并丢弃的只有 leader 那一键（Copilot 不会漏给系统）。
            Assert.False(completed.Swallow, "没配「吞掉触发键」时最后一个键照旧放行");
        });

        yield return new TestCase("全按宏：严格模式下按下组合之外的键 → 立刻放行（组合已不可能成局）", () =>
        {
            var engine = EngineWith(Macro("copilot+o", TriggerMode.All, partial: false));

            engine.OnKeyDown(KeyCatalog.VkF23, 0);
            TriggerDecision other = engine.OnKeyDown(KeyX, 1);

            Assert.False(other.LeaderSwallow, "多按了一个键 → 这条严格组合已经作废，必须把扣住的键还给系统");
        });

        yield return new TestCase("全按宏：抢占只给「具体键」，普通字母键不抢（边界如实钉住）", () =>
        {
            // 边界：抢占的判据是"这个键是某条宏关心的键"。所以 leader 抢占只发生在具体键（Copilot/F23）上；
            // 一个与所有宏都无关的键到达时，引擎按既有语义把扣住的 leader 还给系统（顺序宏历来如此）。
            // 要让它继续扣住，需要 Core 给出"这条被扣住的宏还有可能成局"的信号 —— 尚未实现，已登记 ROADMAP。
            var engine = EngineWith(Macro("copilot+o", TriggerMode.All));

            engine.OnKeyDown(KeyCatalog.VkF23, 0);
            Assert.False(engine.OnKeyDown(KeyX, 1).LeaderSwallow, "与所有宏无关的键 → 不维持抢占");
        });

        yield return new TestCase("全按宏：普通修饰键不抢（Ctrl/Alt 单独按下时系统还要正常用它们）", () =>
        {
            var engine = EngineWith(Macro("ctrl+alt+o", TriggerMode.All));

            Assert.False(engine.OnKeyDown(KeyCatalog.VkLControl, 0).LeaderSwallow, "普通修饰键不抢键");
            Assert.False(engine.OnKeyDown(KeyCatalog.VkMenu, 1).LeaderSwallow, "普通修饰键不抢键");
            Assert.True(engine.OnKeyDown(KeyO, 2).Fired, "但组合凑齐照常命中");
        });
    }

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("全局开关：关掉之后普通宏完全不判定（连 leader 都不吞键）", () =>
        {
            var engine = EngineWith(Macro("ctrl+shift+m+a+n", TriggerMode.Sequence));
            engine.MacrosActive = false;

            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyCatalog.VkLShift, 1);
            Assert.False(engine.OnKeyDown(KeyM, 2).Swallow, "关了宏之后连 leader 都不该吞键（否则更糟）");
            Assert.False(engine.OnKeyDown(KeyA, 3).Fired, "关了宏就不该触发");
            Assert.False(engine.OnKeyDown(KeyN, 4).Fired, "把整串走完也不该触发");
        });

        yield return new TestCase("全局开关：豁免动作在关闭状态下仍然能触发（否则开关只能关不能开）", () =>
        {
            MacroDefinition normal = Macro("ctrl+shift+m+a+n", TriggerMode.Sequence);
            MacroDefinition toggle = Macro("ctrl+alt+t", partial: false);
            toggle.IgnoresGlobalSwitch = true;

            var engine = EngineWith(normal, toggle);
            engine.MacrosActive = false;

            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyCatalog.VkMenu, 1);
            TriggerDecision decision = engine.OnKeyDown(KeyT, 2);

            Assert.True(decision.Fired && decision.MacroIndex == 1,
                $"豁免动作必须仍然能触发（toggle_all 的用途就是把开关按回来），实际 {decision.MacroIndex}");
        });

        yield return new TestCase("全局开关：开关是双向的 —— 关掉再打开，普通宏恢复", () =>
        {
            var engine = EngineWith(Macro("ctrl+alt+t", partial: false));

            engine.MacrosActive = false;
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyCatalog.VkMenu, 1);
            Assert.False(engine.OnKeyDown(KeyT, 2).Fired, "关着的时候不该触发");

            engine.OnKeyUp(KeyT);
            engine.OnKeyUp(KeyCatalog.VkMenu);
            engine.OnKeyUp(KeyCatalog.VkLControl);

            engine.MacrosActive = true;
            engine.OnKeyDown(KeyCatalog.VkLControl, 3);
            engine.OnKeyDown(KeyCatalog.VkMenu, 4);
            Assert.True(engine.OnKeyDown(KeyT, 5).Fired, "打开之后照常触发");
        });

        yield return new TestCase("全按触发：三个键同时按下才触发", () =>
        {
            var engine = EngineWith(Macro("ctrl+alt+t", partial: false));

            Assert.False(engine.OnKeyDown(KeyCatalog.VkLControl, 0).Fired, "只按 ctrl 不触发");
            Assert.False(engine.OnKeyDown(KeyCatalog.VkLMenu, 1).Fired, "再按 alt 仍不触发");
            var decision = engine.OnKeyDown(KeyT, 2);
            Assert.True(decision.Fired, "按下 t 触发");
        });

        yield return new TestCase("全按触发：严格模式拒绝多余按键，非完全匹配接受", () =>
        {
            var strict = EngineWith(Macro("ctrl+alt+t", partial: false));
            strict.OnKeyDown(KeyCatalog.VkLControl, 0);
            strict.OnKeyDown(KeyCatalog.VkLMenu, 1);
            strict.OnKeyDown(KeyCatalog.VkLShift, 2);
            Assert.False(strict.OnKeyDown(KeyT, 3).Fired, "多按了 shift，严格模式不应触发");

            var partial = EngineWith(Macro("ctrl+alt+t", partial: true));
            partial.OnKeyDown(KeyCatalog.VkLControl, 0);
            partial.OnKeyDown(KeyCatalog.VkLMenu, 1);
            partial.OnKeyDown(KeyCatalog.VkLShift, 2);
            Assert.True(partial.OnKeyDown(KeyT, 3).Fired, "非完全匹配允许额外按键");
        });

        yield return new TestCase("全按触发：通用修饰键由任意一侧按下即可", () =>
        {
            var engine = EngineWith(Macro("ctrl+t", partial: false));
            engine.OnKeyDown(KeyCatalog.VkRControl, 0);
            Assert.True(engine.OnKeyDown(KeyT, 1).Fired, "右 Ctrl 应满足 ctrl");
        });

        yield return new TestCase("全按触发：吞键标志随判定返回", () =>
        {
            var engine = EngineWith(Macro("ctrl+t", partial: false, blockOriginal: true));
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            var decision = engine.OnKeyDown(KeyT, 1);
            Assert.True(decision.Fired && decision.Swallow, "命中且要求吞键");
        });

        yield return new TestCase("全按触发：长按自动重复不重复触发", () =>
        {
            var engine = EngineWith(Macro("ctrl+alt+t", partial: false));
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyCatalog.VkLMenu, 1);
            Assert.True(engine.OnKeyDown(KeyT, 2).Fired, "首次按下触发");
            Assert.False(engine.OnKeyDown(KeyT, 3).Fired, "自动重复不触发");
            engine.OnKeyUp(KeyT);
            Assert.True(engine.OnKeyDown(KeyT, 4).Fired, "松开再按可再次触发");
        });

        yield return new TestCase("顺序触发：保持修饰键后依次按键", () =>
        {
            var engine = EngineWith(Macro("ctrl+shift+m+a+n", TriggerMode.Sequence));

            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyCatalog.VkLShift, 1);
            Assert.False(engine.OnKeyDown(KeyM, 2).Fired, "第一步不触发");
            Assert.False(engine.OnKeyDown(KeyA, 3).Fired, "第二步不触发");
            Assert.True(engine.OnKeyDown(KeyN, 4).Fired, "第三步触发");
        });

        yield return new TestCase("顺序触发：缺少保持键则不推进", () =>
        {
            var engine = EngineWith(Macro("ctrl+m+a", TriggerMode.Sequence));
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyM, 1);
            engine.OnKeyUp(KeyCatalog.VkLControl);
            Assert.False(engine.OnKeyDown(KeyA, 2).Fired, "修饰键已松开，不应触发");
        });

        yield return new TestCase("顺序触发：修饰键中途释放会重置进度", () =>
        {
            var engine = EngineWith(Macro("ctrl+m+a", TriggerMode.Sequence));
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyM, 1);
            engine.OnKeyUp(KeyM);
            engine.OnKeyUp(KeyCatalog.VkLControl);

            engine.OnKeyDown(KeyCatalog.VkLControl, 2);
            Assert.False(engine.OnKeyDown(KeyA, 3).Fired, "进度已被重置，直接按 a 不触发");
            engine.OnKeyUp(KeyA);
            Assert.False(engine.OnKeyDown(KeyM, 4).Fired, "重新从第一步开始，只按 m 不触发");
            engine.OnKeyUp(KeyM);
            Assert.True(engine.OnKeyDown(KeyA, 5).Fired, "完整走完才触发");
        });

        yield return new TestCase("顺序触发：允许重复普通键", () =>
        {
            var engine = EngineWith(Macro("ctrl+a+a", TriggerMode.Sequence));
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            Assert.False(engine.OnKeyDown(KeyA, 1).Fired, "第一次 a 不触发");
            engine.OnKeyUp(KeyA);
            Assert.True(engine.OnKeyDown(KeyA, 2).Fired, "第二次 a 触发");
        });

        yield return new TestCase("顺序触发：进度超时会作废（旧版死常量在这里复活）", () =>
        {
            var engine = EngineWith(Macro("ctrl+m+a", TriggerMode.Sequence));

            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyM, 100);
            Assert.False(engine.OnKeyDown(KeyA, 100 + TriggerSpec.DefaultSequenceTimeoutMs + 1).Fired,
                "超过超时后不应继续推进");
        });

        yield return new TestCase("顺序触发：超时之内仍可完成", () =>
        {
            var engine = EngineWith(Macro("ctrl+m+a", TriggerMode.Sequence));
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyM, 100);
            Assert.True(engine.OnKeyDown(KeyA, 100 + TriggerSpec.DefaultSequenceTimeoutMs - 1).Fired,
                "超时前最后一步应触发");
        });

        yield return new TestCase("顺序触发：长按自动重复不推进进度", () =>
        {
            var engine = EngineWith(Macro("ctrl+a+a", TriggerMode.Sequence));
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyA, 1);
            Assert.False(engine.OnKeyDown(KeyA, 2).Fired, "同一次按住的重复事件不推进");
        });

        yield return new TestCase("顺序触发：一个键可以出现多次（copilot+p+n+p）", () =>
        {
            var engine = EngineWith(Macro("copilot+p+n+p", TriggerMode.Sequence));

            engine.OnKeyDown(KeyCatalog.VkF23, 0);
            Assert.False(engine.OnKeyDown(KeyP, 1).Fired, "第一步 p");
            engine.OnKeyUp(KeyP);                       // 同一个键要算两步，就必须先松开（长按自动重复不算）
            Assert.False(engine.OnKeyDown(KeyN, 2).Fired, "第二步 n");
            engine.OnKeyUp(KeyN);
            Assert.True(engine.OnKeyDown(KeyP, 3).Fired, "第三步又是 p —— 重复键必须能触发");
        });

        yield return new TestCase("顺序触发：p+p 必须按两次（一次按下不能被当成两步）", () =>
        {
            var engine = EngineWith(Macro("copilot+p+p", TriggerMode.Sequence));

            engine.OnKeyDown(KeyCatalog.VkF23, 0);
            Assert.False(engine.OnKeyDown(KeyP, 1).Fired, "第一次 p 只走第一步");
            Assert.False(engine.OnKeyDown(KeyP, 2).Fired, "长按自动重复不得推进到第二步");
            engine.OnKeyUp(KeyP);
            Assert.True(engine.OnKeyDown(KeyP, 3).Fired, "松开再按才算第二步");
        });

        yield return new TestCase("顺序触发：修饰键之外还能塞下 10 个按键", () =>
        {
            const string text = "copilot+a+s+d+f+g+h+j+k+l+q";
            var engine = EngineWith(Macro(text, TriggerMode.Sequence));

            int[] steps =
            {
                0x41, 0x53, 0x44, 0x46, 0x47, 0x48, 0x4A, 0x4B, 0x4C, 0x51,
            };

            engine.OnKeyDown(KeyCatalog.VkF23, 0);
            for (int i = 0; i < steps.Length - 1; i++)
            {
                Assert.False(engine.OnKeyDown(steps[i], i + 1).Fired, $"第 {i + 1} 步不该触发");
            }

            Assert.True(engine.OnKeyDown(steps[^1], 99).Fired, "第 10 个按键触发");
        });

        yield return new TestCase("全局开关与单宏开关：关闭时不触发", () =>
        {
            var engine = EngineWith(Macro("ctrl+t", partial: false));
            engine.MacrosActive = false;
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            Assert.False(engine.OnKeyDown(KeyT, 1).Fired, "全局宏关闭时不触发");

            engine.MacrosActive = true;
            engine.OnKeyUp(KeyT);
            Assert.True(engine.OnKeyDown(KeyT, 2).Fired, "重新打开后恢复触发");

            var disabled = EngineWith(Macro("ctrl+t", partial: false, enabled: false));
            disabled.OnKeyDown(KeyCatalog.VkLControl, 0);
            Assert.False(disabled.OnKeyDown(KeyT, 1).Fired, "宏自身禁用时不触发");
        });

        yield return new TestCase("候选索引：无关按键不会被判定", () =>
        {
            var engine = EngineWith(Macro("ctrl+alt+t", partial: false));
            Assert.True(engine.Set.IsInteresting(KeyCatalog.VkLControl), "ctrl 是相关键");
            Assert.True(engine.Set.IsInteresting(KeyCatalog.VkRControl), "右 ctrl 也在兴趣位图内");
            Assert.True(engine.Set.IsInteresting(KeyT), "t 是相关键");
            Assert.False(engine.Set.IsInteresting(KeyX), "x 与该宏无关");
            Assert.Equal(0, engine.Set.CandidatesFor(KeyX).Length, "无关按键没有候选宏");
        });

        yield return new TestCase("状态恢复：ResetInputState 清空按下集合与进度", () =>
        {
            var engine = EngineWith(Macro("ctrl+m+a", TriggerMode.Sequence));
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyM, 1);
            Assert.True(engine.PressedCount > 0, "有按下的键");

            engine.ResetInputState();
            Assert.Equal(0, engine.PressedCount, "按下集合被清空");
            Assert.False(engine.OnKeyDown(KeyA, 2).Fired, "进度被清空后不会误触发");
        });

        yield return new TestCase("带左右标记的修饰键只认自己那一侧：Lctrl 不认右 Ctrl（0.2.1）", () =>
        {
            var engine = EngineWith(Macro("Lctrl+a", partial: false));
            engine.OnKeyDown(KeyCatalog.VkRControl, 0);
            Assert.False(engine.OnKeyDown(KeyA, 1).Fired, "写了 Lctrl 就不该被右 Ctrl 触发");

            var again = EngineWith(Macro("Lctrl+a", partial: false));
            again.OnKeyDown(KeyCatalog.VkLControl, 0);
            Assert.True(again.OnKeyDown(KeyA, 1).Fired, "左 Ctrl 仍应触发");
        });

        yield return new TestCase("带左右标记的修饰键只认自己那一侧：Ralt 不认左 Alt", () =>
        {
            var engine = EngineWith(Macro("Ralt+b", partial: false));
            engine.OnKeyDown(KeyCatalog.VkLMenu, 0);
            Assert.False(engine.OnKeyDown(KeyB, 1).Fired, "写了 Ralt 就不该被左 Alt 触发");

            var again = EngineWith(Macro("Ralt+b", partial: false));
            again.OnKeyDown(KeyCatalog.VkRMenu, 0);
            Assert.True(again.OnKeyDown(KeyB, 1).Fired, "右 Alt 仍应触发");
        });

        yield return new TestCase("不带左右标记的修饰键：两侧都能触发（Ctrl / Alt）", () =>
        {
            var ctrl = EngineWith(Macro("ctrl+b", partial: false));
            ctrl.OnKeyDown(KeyCatalog.VkRControl, 0);
            Assert.True(ctrl.OnKeyDown(KeyB, 1).Fired, "不写左右的 ctrl 应当接受右 Ctrl");

            var alt = EngineWith(Macro("alt+b", partial: false));
            alt.OnKeyDown(KeyCatalog.VkLMenu, 0);
            Assert.True(alt.OnKeyDown(KeyB, 1).Fired, "不写左右的 alt 应当接受左 Alt");
        });

        yield return new TestCase("Shift 仍区分左右：写 Lshift 的宏不认右 Shift（保持既有语义）", () =>
        {
            var engine = EngineWith(Macro("Lshift+c", partial: false));
            engine.OnKeyDown(KeyCatalog.VkRShift, 0);
            Assert.False(engine.OnKeyDown(KeyC, 1).Fired, "右 Shift 不应满足要求左 Shift 的宏");

            var again = EngineWith(Macro("Lshift+c", partial: false));
            again.OnKeyDown(KeyCatalog.VkLShift, 0);
            Assert.True(again.OnKeyDown(KeyC, 1).Fired, "左 Shift 仍应触发");
        });

        yield return new TestCase("状态恢复：清空后被抹掉的键抬起不算 up-without-down（S6，Alt+Tab 形状）", () =>
        {
            var engine = EngineWith(Macro("ctrl+m+a", TriggerMode.Sequence));
            int ups = 0;
            engine.KeyUpWithoutDown += _ => ups++;

            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyM, 1);

            // 前台变化 → 切套 → 清空（含仍按着的 Ctrl）。之后 Ctrl/M 的抬起照常到达。
            engine.ResetInputState();
            engine.OnKeyUp(KeyCatalog.VkLControl);
            engine.OnKeyUp(KeyM);

            Assert.Equal(0, ups, "被我们自己抹掉的按下，其抬起是合法收尾，不该计入 up-without-down");

            // 影子只兜一轮：同一个键再抬一次就没有依据了，仍应计数。
            engine.OnKeyUp(KeyCatalog.VkLControl);
            Assert.Equal(1, ups, "影子用掉之后，真正的 up-without-down 仍要计数");

            // 完全没按下过的键也不受影响。
            engine.OnKeyUp(KeyX);
            Assert.Equal(2, ups, "无关按键的抬起照旧计数");
        });

        yield return new TestCase("状态恢复：重新加载配置会清空进度", () =>
        {
            var macro = Macro("ctrl+m+a", TriggerMode.Sequence);
            var engine = EngineWith(macro);
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            engine.OnKeyDown(KeyM, 1);

            engine.Reload(new[] { macro });
            engine.OnKeyDown(KeyCatalog.VkLControl, 2);
            Assert.False(engine.OnKeyDown(KeyA, 3).Fired, "旧进度不应残留");
        });

        yield return new TestCase("真实配置：win+Lshift+copilot+字母 这类 leader 序列必须能触发", () =>
        {
            // 取自使用者的真实配置：按住 win+Lshift+copilot，再依次敲两个字母。
            var engine = EngineWith(Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence));

            engine.OnKeyDown(KeyCatalog.VkLWin, 0);
            engine.OnKeyDown(KeyCatalog.VkLShift, 1);
            engine.OnKeyDown(KeyCatalog.VkF23, 2);
            Assert.False(engine.OnKeyDown(KeyM, 3).Fired, "第一步不触发");
            engine.OnKeyUp(KeyM);
            Assert.True(engine.OnKeyDown(KeyC, 4).Fired, "第二步触发");
        });

        yield return new TestCase("真实配置：按住右 Shift 时不应触发要求左 Shift 的序列", () =>
        {
            var engine = EngineWith(Macro("win+Lshift+copilot+m+c", TriggerMode.Sequence));

            engine.OnKeyDown(KeyCatalog.VkLWin, 0);
            engine.OnKeyDown(KeyCatalog.VkRShift, 1);   // 右键的 Shift
            engine.OnKeyDown(KeyCatalog.VkF23, 2);
            engine.OnKeyDown(KeyM, 3);
            engine.OnKeyUp(KeyM);
            Assert.False(engine.OnKeyDown(KeyC, 4).Fired, "左右 Shift 必须区分");
        });

        yield return new TestCase("坏配置：无法编译的宏被跳过并给出告警，不影响其它宏", () =>
        {
            var broken = new MacroDefinition { Id = "bad", Name = "坏宏", TriggerText = "bogus+key" };
            string? error = broken.Compile();
            Assert.True(error is not null, "坏热键应编译失败");

            var good = Macro("ctrl+t", partial: false);
            var engine = EngineWith(broken, good);

            Assert.Equal(1, engine.Set.Count, "只有可用的宏进入编译集合");
            Assert.Equal(1, engine.LastWarnings.Count, "产生一条告警");
            engine.OnKeyDown(KeyCatalog.VkLControl, 0);
            Assert.True(engine.OnKeyDown(KeyT, 1).Fired, "好宏仍然工作");
        });
    }
}
