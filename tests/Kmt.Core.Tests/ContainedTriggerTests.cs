using Kmt.Core.Keys;
using Kmt.Core.Model;
using Kmt.Core.Triggers;

namespace Kmt.Core.Tests;

/// <summary>
/// 触发条件互相重叠的顺序宏：短的那条不得抢跑，长的要能命中，**而且不能两条都触发**。
///
/// 使用者真实配置里的那一对：
///   `MC    = shift+win+copilot+m+c`
///   `comic = shift+win+copilot+j+m+c+o+m+i+c`
/// 注意 `m,c` 出现在 comic 的**中间**（不是前缀）。旧实现只在"短的是长的前缀"时才会让位，
/// 于是这条实际配置按到第 3 个键 MC 就抢跑触发，敲完 comic 又触发一次 —— 使用者实测的"同时触发两个宏"。
///
/// 这一轮冻结的语义（两条一起才成立）：
///  · **严格模式**（非完全匹配=关）：从保持键按下起，按到任何不是"当前期待步骤"的普通按键 → 这条宏本次作废。
///    于是按 `j` 时 MC 当场出局，根本轮不到它抢跑；
///  · **让位**（严格/宽松一视同仁）：已凑齐的宏，若有一条更长且仍活着的宏**在它的进度处整段包含**它的步骤，
///    就先扣住，等长的凑齐 / 挡住它的那条死掉 / 松手 / 超时再结算。
///
/// 这里用更短的等价形态（ctrl+alt 作保持键）复现同一条链。
/// </summary>
internal static class ContainedTriggerTests
{
    private const int KeyM = 0x4D;
    private const int KeyC = 0x43;
    private const int KeyO = 0x4F;
    private const int KeyI = 0x49;
    private const int KeyJ = 0x4A;
    private const int KeyX = 0x58;
    private const int KeyY = 0x59;
    private const int KeyZ = 0x5A;

    /// <summary>造一条顺序宏（保持键 ctrl+alt，步骤键由 <paramref name="steps"/> 给出）。</summary>
    private static MacroDefinition Sequence(string id, string steps, bool partial = false, bool blockOriginal = true)
    {
        var macro = new MacroDefinition
        {
            Id = id,
            Name = id,
            TriggerText = "ctrl+alt+" + steps,
            TriggerMode = TriggerMode.Sequence,
            PartialMatch = partial,
            BlockOriginal = blockOriginal,
        };

        string? error = macro.Compile();
        Assert.True(error is null, $"宏 {id} 的热键应当能编译（{error}）");

        // 把切分打出来：这条链的判据全都建立在"保持键 / 步骤键怎么切"上。
        var trigger = macro.Trigger!;
        Console.WriteLine($"       · {id} 「{macro.TriggerText}」steps=[{string.Join(",", trigger.Steps)}] " +
                          $"held=[{string.Join(",", trigger.HeldKeys)}] partial={trigger.PartialMatch}");

        return macro;
    }

    /// <summary>造一条全按宏（严格：按下集合必须与键集合完全相同）。</summary>
    private static MacroDefinition Chord(string id, string hotkey, bool partial = false)
    {
        var macro = new MacroDefinition
        {
            Id = id,
            Name = id,
            TriggerText = hotkey,
            TriggerMode = TriggerMode.All,
            PartialMatch = partial,
            BlockOriginal = true,
        };

        string? error = macro.Compile();
        Assert.True(error is null, $"宏 {id} 的热键应当能编译（{error}）");
        return macro;
    }

    /// <summary>前缀那一对：MC（短）在前、comic（长）在后，两条都严格。</summary>
    private static TriggerEngine Started()
    {
        var engine = new TriggerEngine();
        engine.Reload(new[] { Sequence("MC", "m+c"), Sequence("comic", "m+c+o+m+i+c") });
        return engine;
    }

    /// <summary>使用者真实配置的那一对：comic 的步骤里 `m,c` 在中间，两条都严格。</summary>
    private static TriggerEngine StartedReal()
    {
        var engine = new TriggerEngine();
        engine.Reload(new[] { Sequence("MC", "m+c"), Sequence("comic", "j+m+c+o+m+i+c") });
        return engine;
    }

    /// <summary>同样一对，但两条都是宽松（非完全匹配=开）。</summary>
    private static TriggerEngine StartedLoose()
    {
        var engine = new TriggerEngine();
        engine.Reload(new[] { Sequence("MC", "m+c", partial: true), Sequence("comic", "j+m+c+o+m+i+c", partial: true) });
        return engine;
    }

    private static TriggerDecision Down(TriggerEngine engine, int vk, long nowMs = 0) => engine.OnKeyDown(vk, nowMs);

    private static void HoldLeader(TriggerEngine engine)
    {
        Down(engine, KeyCatalog.VkControl);
        Down(engine, KeyCatalog.VkMenu);
    }

    /// <summary>按住 ctrl+alt 并依次**敲**给的步骤键（每步按下再放开，跟真人打字一样）。</summary>
    private static TriggerDecision Type(TriggerEngine engine, params int[] keys)
    {
        HoldLeader(engine);

        TriggerDecision last = TriggerDecision.None;
        foreach (int key in keys)
        {
            last = Down(engine, key);
            if (last.Fired) return last;                 // 已经命中就别再敲了

            TriggerDecision up = engine.OnKeyUp(key);
            if (up.Fired) return up;
        }

        return last;
    }

    public static IEnumerable<TestCase> Cases()
    {
        // ---------------- 让位本身（严格模式） ----------------

        yield return new TestCase("互相包含：短的凑齐时不得抢跑（还有更长候选活着 → 扣住并吞键）", () =>
        {
            var engine = Started();

            TriggerDecision decision = Type(engine, KeyM, KeyC);

            Assert.True(!decision.Fired, "MC 已满足，但 comic 仍有可能 —— 不能在这里触发");
            Assert.True(decision.HeldForLonger, "应当明确报告「已完成但被扣住」");
            Assert.True(decision.Swallow, "扣住期间这个键必须吞掉（否则原按键会漏给系统）");
            Assert.True(decision.HeldMacroIndex == 0, $"被扣住的应当是 MC（下标 0），实际 {decision.HeldMacroIndex}");
        });

        yield return new TestCase("互相包含：最长的那条一旦凑齐就当场命中（它已经没有更长候选了）", () =>
        {
            var engine = Started();

            TriggerDecision decision = Type(engine, KeyM, KeyC, KeyO, KeyM, KeyI, KeyC);

            Assert.True(decision.Fired && decision.MacroIndex == 1,
                $"comic 凑齐就应当命中（下标 1），实际 {decision.MacroIndex}");

            TriggerDecision afterRelease = engine.OnKeyUp(KeyCatalog.VkControl);
            Assert.True(!afterRelease.Fired, "已经命中过的宏不该在放开时再触发一次");
        });

        yield return new TestCase("互相包含：只按到短的那条、松手后仍命中 MC", () =>
        {
            var engine = Started();

            TriggerDecision held = Type(engine, KeyM, KeyC);
            Assert.True(held.HeldForLonger, "先扣住");

            TriggerDecision settled = engine.OnKeyUp(KeyCatalog.VkControl);
            Assert.True(settled.Fired && settled.MacroIndex == 0,
                $"只完成 MC 时应当命中 MC（下标 0），实际 {settled.MacroIndex}");
        });

        yield return new TestCase("互相包含：更长候选被打断 → 立刻命中短的那条（不等超时）", () =>
        {
            var engine = Started();

            Type(engine, KeyM, KeyC);
            TriggerDecision afterBreak = Down(engine, KeyX);   // comic 期待 o，收到了 x → comic 作废

            Assert.True(afterBreak.Fired, "更长候选已经不可能，应当立刻结算");
            Assert.True(afterBreak.MacroIndex == 0, $"应当命中 MC（下标 0），实际 {afterBreak.MacroIndex}");
        });

        yield return new TestCase("互相包含：进度超时后按最长结算（时限沿用每条宏自己的顺序超时）", () =>
        {
            var engine = Started();

            Type(engine, KeyM, KeyC);
            // 下一个按键事件的时间超过超时（默认 3000ms）→ 结算
            TriggerDecision afterTimeout = Down(engine, KeyX, nowMs: 10_000);

            Assert.True(afterTimeout.Fired && afterTimeout.MacroIndex == 0,
                $"超时后应当结算出 MC（下标 0），实际 {afterTimeout.MacroIndex}");
        });

        yield return new TestCase("没有更长候选时照旧立刻触发（这条语义不能被改慢）", () =>
        {
            var engine = new TriggerEngine();
            engine.Reload(new[] { Sequence("MC", "m+c") });

            TriggerDecision decision = Type(engine, KeyM, KeyC);

            Assert.True(decision.Fired && decision.MacroIndex == 0, "没有更长候选就该当场触发");
            Assert.True(!decision.HeldForLonger, "不该报告「被扣住」");
        });

        yield return new TestCase("互相包含：扣住的那条不会因为后面又敲到它的第一步就被打回原形", () =>
        {
            var engine = Started();   // MC = m+c（短）、comic = m+c+o+m+i+c（长）

            Type(engine, KeyM, KeyC);            // MC 凑齐 → 被扣住（comic 还活着）
            Down(engine, KeyO);                  // 继续敲 comic：第 3 步
            engine.OnKeyUp(KeyO);
            Down(engine, KeyM);                  // 第 4 步恰好又匹配 MC 的第一步
            engine.OnKeyUp(KeyM);

            TriggerDecision settled = engine.OnKeyUp(KeyCatalog.VkControl);
            Assert.True(settled.Fired && settled.MacroIndex == 0,
                $"MC 早就凑齐了，松手时应当结算出它（不能被后来的那个 m 打回原形），实际 {settled.MacroIndex}");
        });

        // ---------------- 使用者真实配置（comic 带 j，两条都严格） ----------------

        yield return new TestCase("真实配置：完整敲 comic 只触发 comic，MC 全程不触发（双触发的回归）", () =>
        {
            var engine = StartedReal();

            TriggerDecision decision = Type(engine, KeyJ, KeyM, KeyC, KeyO, KeyM, KeyI, KeyC);

            Assert.True(decision.Fired, "敲完 comic 必须命中");
            Assert.True(decision.MacroIndex == 1, $"应当命中 comic（下标 1），实际 {decision.MacroIndex}");

            TriggerDecision afterRelease = engine.OnKeyUp(KeyCatalog.VkControl);
            Assert.True(!afterRelease.Fired, "松手时不能再冒出第二条（MC 早在 j 那一下就已经作废）");
        });

        yield return new TestCase("真实配置：只敲 m、c → 立刻触发 MC（comic 还没开始推进，不让位、不等松手）", () =>
        {
            var engine = StartedReal();

            TriggerDecision decision = Type(engine, KeyM, KeyC);

            Assert.True(decision.Fired && decision.MacroIndex == 0,
                $"comic 的进度还是 0，MC 没有理由等 —— 应当当场命中 MC，实际 {decision.MacroIndex}");
            Assert.True(!decision.HeldForLonger, "不该被扣住");
        });

        yield return new TestCase("真实配置：敲 j、m、c 之后停手 → 什么都不触发（MC 已被 j 作废）", () =>
        {
            var engine = StartedReal();

            TriggerDecision last = Type(engine, KeyJ, KeyM, KeyC);
            Assert.True(!last.Fired, "comic 没敲完、MC 已经被 j 作废 —— 这一次不该有任何宏触发");

            TriggerDecision onRelease = engine.OnKeyUp(KeyCatalog.VkControl);
            Assert.True(!onRelease.Fired, "松手也不该补触发（使用者：此时应该没有匹配）");
        });

        // ---------------- 严格模式的"作废" ----------------

        yield return new TestCase("严格：按错一个键就把这条宏本次作废（之后再完整敲也不触发）", () =>
        {
            var engine = new TriggerEngine();
            engine.Reload(new[] { Sequence("MC", "m+c") });

            HoldLeader(engine);

            Down(engine, KeyX);                     // 谁都不认识这个键 → MC 本次作废
            TriggerDecision first = Down(engine, KeyM);
            Assert.True(!first.Fired, "作废之后第一步不该推进");

            engine.OnKeyUp(KeyM);
            TriggerDecision second = Down(engine, KeyC);
            Assert.True(!second.Fired, "作废之后即使把剩下的键敲完也不该触发");
        });

        yield return new TestCase("严格：松开保持键就把作废清掉（松手重来能正常触发）", () =>
        {
            var engine = new TriggerEngine();
            engine.Reload(new[] { Sequence("MC", "m+c") });

            HoldLeader(engine);
            Down(engine, KeyX);
            engine.OnKeyUp(KeyCatalog.VkControl);
            engine.OnKeyUp(KeyCatalog.VkMenu);
            engine.OnKeyUp(KeyX);

            TriggerDecision decision = Type(engine, KeyM, KeyC);
            Assert.True(decision.Fired && decision.MacroIndex == 0, "松手之后重新敲应当照常触发");
        });

        yield return new TestCase("严格：不属于保持键的普通修饰键忽略不计（Ctrl 不算外来键）", () =>
        {
            var engine = new TriggerEngine();
            engine.Reload(new[] { Sequence("MC", "alt+m+c") });   // 保持键只有 alt

            Down(engine, KeyCatalog.VkMenu);
            Down(engine, KeyCatalog.VkControl);                    // 环境键，不该把 MC 作废
            Down(engine, KeyM);
            engine.OnKeyUp(KeyM);
            TriggerDecision decision = Down(engine, KeyC);

            Assert.True(decision.Fired && decision.MacroIndex == 0,
                "多按了一个无关的修饰键不该让这条宏作废");
        });

        // ---------------- 宽松模式（非完全匹配=开） ----------------

        yield return new TestCase("宽松：外来键忽略 → MC 会凑齐，但仍然让位给更长的 comic（松手结算）", () =>
        {
            var engine = StartedLoose();

            TriggerDecision decision = Type(engine, KeyJ, KeyM, KeyC);

            Assert.True(!decision.Fired, "宽松模式也一样让位（否则双触发只是从严格模式搬到宽松模式）");
            Assert.True(decision.HeldForLonger && decision.HeldMacroIndex == 0, "被扣住的应当是 MC");

            TriggerDecision settled = engine.OnKeyUp(KeyCatalog.VkControl);
            Assert.True(settled.Fired && settled.MacroIndex == 0, "comic 没敲完 → 按最长结算出 MC");
        });

        yield return new TestCase("宽松：两条不重叠时立刻触发（让位只在真的有窗口时生效）", () =>
        {
            var engine = new TriggerEngine();
            engine.Reload(new[] { Sequence("MC", "m+c", partial: true), Sequence("other", "x+y+z", partial: true) });

            TriggerDecision decision = Type(engine, KeyM, KeyC);

            Assert.True(decision.Fired && decision.MacroIndex == 0, "别的宏跟这次输入无关，不该拖住 MC");
        });

        // ---------------- 全按（组合键）模式 ----------------

        yield return new TestCase("全按：超集关系下短的先扣住，按全长的键 → 只触发最长的那条", () =>
        {
            var engine = new TriggerEngine();
            engine.Reload(new[] { Chord("short", "ctrl+alt+m"), Chord("long", "ctrl+alt+m+c") });

            Down(engine, KeyCatalog.VkControl);
            Down(engine, KeyCatalog.VkMenu);
            TriggerDecision held = Down(engine, KeyM);

            Assert.True(!held.Fired, "更长的 ctrl+alt+m+c 还有可能成局 → 先扣住");
            Assert.True(held.HeldForLonger && held.HeldMacroIndex == 0, "被扣住的是 short（下标 0）");

            TriggerDecision full = Down(engine, KeyC);
            Assert.True(full.Fired && full.MacroIndex == 1,
                $"全长的那条应当命中（下标 1），实际 {full.MacroIndex}");

            Assert.True(!engine.OnKeyUp(KeyCatalog.VkControl).Fired, "命中之后松手不该再冒出短的");
        });

        yield return new TestCase("全按：扣住的组合键必须在松手时结算（旧实现会把这次触发彻底丢掉）", () =>
        {
            var engine = new TriggerEngine();
            engine.Reload(new[] { Chord("short", "ctrl+alt+m"), Chord("long", "ctrl+alt+m+c") });

            Down(engine, KeyCatalog.VkControl);
            Down(engine, KeyCatalog.VkMenu);
            Assert.True(!Down(engine, KeyM).Fired, "先扣住");

            TriggerDecision settled = engine.OnKeyUp(KeyCatalog.VkMenu);
            Assert.True(settled.Fired && settled.MacroIndex == 0,
                $"松开修饰键时应当结算出 short（下标 0），实际 {settled.MacroIndex}");
        });

        yield return new TestCase("全按：更长候选被外来键排除 → 立刻触发短的", () =>
        {
            var engine = new TriggerEngine();
            engine.Reload(new[] { Chord("short", "ctrl+alt+m"), Chord("long", "ctrl+alt+m+c") });

            Down(engine, KeyCatalog.VkControl);
            Down(engine, KeyCatalog.VkMenu);
            Assert.True(!Down(engine, KeyM).Fired, "先扣住");

            TriggerDecision afterExclude = Down(engine, KeyX);   // x 不属于长的键集合 → 长的出局
            Assert.True(afterExclude.Fired && afterExclude.MacroIndex == 0,
                $"更长的候选已被排除，应当立刻结算出 short，实际 {afterExclude.MacroIndex}");
        });

        yield return new TestCase("全按：严格模式不引入作废（按过又松开的额外键不影响之后命中）", () =>
        {
            var engine = new TriggerEngine();
            engine.Reload(new[] { Chord("only", "ctrl+alt+m") });

            Down(engine, KeyCatalog.VkControl);
            Down(engine, KeyCatalog.VkMenu);
            Down(engine, KeyX);
            engine.OnKeyUp(KeyX);

            TriggerDecision decision = Down(engine, KeyM);
            Assert.True(decision.Fired && decision.MacroIndex == 0,
                "组合键只有键位状态，没有输入流 —— 松开的额外键不该把它作废");
        });
    }
}
