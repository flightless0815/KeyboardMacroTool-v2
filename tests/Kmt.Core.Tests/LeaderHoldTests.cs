using Kmt.Core.Input;
using Kmt.Core.Keys;

namespace Kmt.Core.Tests;

/// <summary>
/// leader 延迟窗口（扣住 → 命中 / 回放）。
///
/// 这组用例逐条对应使用者给的规则：
///  · 按住 Copilot 再按 m+c → 全部吞掉、执行宏；
///  · 按住 Copilot 再按 a（宏列表里没有匹配）→ 立刻回放，两个键都还给系统；
///  · 按一下 Copilot 立刻松开 → 回放，Copilot 原生功能照常；
///  · 按住不动超过时限 → 回放。
/// </summary>
internal static class LeaderHoldTests
{
    private const int KeyM = 0x4D;
    private const int KeyC = 0x43;
    private const int KeyA = 0x41;
    private const int KeyB = 0x42;

    /// <summary>模拟"按住 Copilot 键"：硬件把它报成 win + Lshift + F23 三个事件。</summary>
    private static LeaderHoldSession Started(long nowMs = 0)
    {
        var session = new LeaderHoldSession();
        session.Begin(nowMs,
            chordKeys: new[] { KeyCatalog.VkLWin, KeyCatalog.VkLShift },
            distinctiveKey: KeyCatalog.VkF23);
        return session;
    }

    private static bool Down(LeaderHoldSession session, int vk, bool continues, long nowMs,
        out LeaderHoldEnd end, out LeaderReplayPlan? plan) =>
        session.OnKey(vk, isDown: true, continues, nowMs, out end, out plan);

    private static bool Up(LeaderHoldSession session, int vk, long nowMs,
        out LeaderHoldEnd end, out LeaderReplayPlan? plan) =>
        session.OnKey(vk, isDown: false, continuesSequence: true, nowMs, out end, out plan);

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("延迟窗口：按住 Copilot 再按 m、c → 全部吞掉，不产生回放", () =>
        {
            var session = Started();

            bool m = Down(session, KeyM, continues: true, 100, out LeaderHoldEnd endM, out LeaderReplayPlan? planM);
            Assert.True(m, "步骤键 m 必须被扣住");
            Assert.True(session.IsActive, "还没成局，窗口继续");
            Assert.True(endM == LeaderHoldEnd.None && planM is null, "扣住阶段不产生回放");

            Down(session, KeyC, continues: true, 200, out _, out _);
            session.EndMatched();   // 引擎在 Fire 时调用

            Assert.True(!session.IsActive, "命中后窗口关闭");
        });

        yield return new TestCase("延迟窗口：按住 Copilot 再按 a（没有匹配）→ 立刻回放，两个键都还给系统", () =>
        {
            var session = Started();
            bool swallowA = Down(session, KeyA, continues: false, 100, out LeaderHoldEnd end, out LeaderReplayPlan? plan);

            Assert.True(end == LeaderHoldEnd.Replayed, "没有匹配就该回放");
            Assert.True(!swallowA, "触发回放的这个键要放行（使用者说：直接释放两者）");
            Assert.True(!session.IsActive, "窗口关闭，之后不再拦截");

            Assert.True(plan is not null, "必须给出回放计划");
            // win/shift 的按下此前已经放行给系统 → 不必补按下；Copilot(F23) 被扣住了 → 必须补按下。
            Assert.SequenceEqual(new[] { KeyCatalog.VkF23 }, plan!.MissingDowns, "缺的按下：Copilot（win/shift 系统早就收到了）");
            // 此刻三个键都还按着（用户没松手）→ 不补松开。
            Assert.SequenceEqual(Array.Empty<int>(), plan.ReleasedUps, "还按着的键不补松开（它们的 up 会自然到来）");
        });

        yield return new TestCase("延迟窗口：按一下 Copilot 立刻松开 → 回放成一次完整的 Copilot 原生按键", () =>
        {
            var session = Started();

            // 硬件顺序：先 win/shift（已放行），再 F23（被扣）——松开顺序相反
            Up(session, KeyCatalog.VkF23, 100, out LeaderHoldEnd end1, out _);
            Assert.True(end1 == LeaderHoldEnd.None, "还有键按着（物理上 win/shift 仍未松开），窗口不能结束");

            Up(session, KeyCatalog.VkLShift, 110, out _, out _);
            bool swallowWinUp = Up(session, KeyCatalog.VkLWin, 120, out LeaderHoldEnd end, out LeaderReplayPlan? plan);

            Assert.True(swallowWinUp, "最后一个释放事件也要吞掉（回放计划里会补上它）");
            Assert.True(end == LeaderHoldEnd.Replayed, "全部松开 → 回放 = Copilot 原生功能");
            Assert.True(plan is not null, "必须给出回放计划");

            // 关键：**先补齐缺的按下，让系统此刻看到完整组合**，再把已松开的键补上 up。
            Assert.SequenceEqual(new[] { KeyCatalog.VkF23 }, plan!.MissingDowns, "补上被扣住的 Copilot 按下");
            Assert.SequenceEqual(
                new[] { KeyCatalog.VkLWin, KeyCatalog.VkLShift, KeyCatalog.VkF23 },
                plan.ReleasedUps,
                "三个键都已松开 → 都要补 up（win/shift 的 up 被我们吞了，系统正停在按下状态）");
        });

        yield return new TestCase("延迟窗口：超过时限（按最后一次按键算）→ 回放", () =>
        {
            var session = Started(nowMs: 0);

            bool swallow = Down(session, KeyM, continues: true, 1_000, out LeaderHoldEnd early, out _);
            Assert.True(swallow && early == LeaderHoldEnd.None, "1 秒还在时限内");

            // 默认 5 秒是**空闲**上限：上一次按键之后又过了 6 秒 → 回放
            bool swallowLate = Down(session, KeyM, continues: true, 7_000, out LeaderHoldEnd end, out LeaderReplayPlan? plan);
            Assert.True(end == LeaderHoldEnd.Replayed, "空闲超过时限必须回放");
            Assert.True(!swallowLate, "触发回放的这个键放行");
            Assert.True(plan is not null && plan.MissingDowns.Count > 0, "回放计划里要有被扣住的键");
        });

        yield return new TestCase("延迟窗口：长序列慢慢敲不会被打断（时限按最后一次按键算，不是按下那一刻）", () =>
        {
            var session = Started(nowMs: 0);

            // 每 4 秒敲一个键：距 leader 按下已经 12 秒，但每次空闲都小于 5 秒。
            // 按"从 leader 按下算"的话，第 6 个键就不认了 —— 那正是"触发没法太长"的成因。
            Assert.True(Down(session, KeyM, true, 4_000, out LeaderHoldEnd e1, out _) && e1 == LeaderHoldEnd.None,
                "4 秒：仍在窗口内");
            Assert.True(Down(session, KeyA, true, 8_000, out LeaderHoldEnd e2, out _) && e2 == LeaderHoldEnd.None,
                "8 秒：仍在窗口内（空闲 4 秒）");
            Assert.True(Down(session, KeyB, true, 12_000, out LeaderHoldEnd e3, out _) && e3 == LeaderHoldEnd.None,
                "12 秒：仍在窗口内");
            Assert.True(session.IsActive, "只要一直有按键，窗口就一直开着");
        });

        yield return new TestCase("延迟窗口：部分匹配后松手 → 回放整组（Copilot + 那个步骤键，一个都不丢）", () =>
        {
            var session = Started();

            Down(session, KeyM, continues: true, 100, out _, out _);   // 只完成了第一步

            Up(session, KeyM, 150, out _, out _);
            Up(session, KeyCatalog.VkLShift, 160, out _, out _);
            Up(session, KeyCatalog.VkF23, 170, out _, out _);
            Up(session, KeyCatalog.VkLWin, 180, out LeaderHoldEnd end, out LeaderReplayPlan? plan);

            Assert.True(end == LeaderHoldEnd.Replayed, "序列没完成 → 回放");
            Assert.SequenceEqual(
                new[] { KeyCatalog.VkF23, KeyM },
                plan!.MissingDowns,
                "被扣住的 Copilot 与 m 都要补按下（使用者选了「回放整组」）");
            Assert.SequenceEqual(
                new[] { KeyCatalog.VkLWin, KeyCatalog.VkLShift, KeyCatalog.VkF23, KeyM },
                plan.ReleasedUps,
                "全部松开，四个键都要补 up");
        });

        yield return new TestCase("延迟窗口：非普通修饰键之外的键（Ctrl）不会打开窗口", () =>
        {
            // 这条规则由引擎判定：IsPlainModifier(vk) 为真时不打开窗口。
            // 这里锁住判定本身 —— 它决定了"打字会不会被扣住"。
            Assert.True(KeyCatalog.IsPlainModifier(KeyCatalog.VkLControl), "Ctrl 是普通修饰键");
            Assert.True(KeyCatalog.IsPlainModifier(KeyCatalog.VkLWin), "Win 是普通修饰键");
            Assert.True(!KeyCatalog.IsPlainModifier(KeyCatalog.VkF23), "Copilot(F23) 不是普通修饰键：它可以被扣住");
            Assert.True(KeyCatalog.IsModifier(KeyCatalog.VkF23), "但它仍按修饰键参与保持键语义");
        });

        yield return new TestCase("延迟窗口：没打开窗口时任何按键都不归它管", () =>
        {
            var session = new LeaderHoldSession();

            Assert.False(session.OnKey(KeyA, true, false, 0, out LeaderHoldEnd end, out LeaderReplayPlan? plan),
                "窗口没打开就不该吞键");
            Assert.True(end == LeaderHoldEnd.None && plan is null, "也不该产生结论");
        });
    }
}
