using Kmt.Core.Input;

namespace Kmt.Core.Tests;

/// <summary>
/// 输入通道存活判定的回归用例。
///
/// 这一组用例的存在理由：用户实际遇到的是"短时间内两次重装"，日志证明那 6 次重装全是
/// **长时间空闲后的第一次按键**被误判成"钩子已死"。那个场景依赖真实硬件输入与消息顺序，
/// 在压测里无法稳定复现（注入输入时钩子回调在注入线程上同步执行，Raw 反而在后），
/// 所以必须把判定逻辑抽成纯函数，在这里逐条钉死。
/// </summary>
internal static class ChannelLivenessTests
{
    private const int Threshold = 5000;

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("存活判定：空闲后第一次按键（单个 Raw 事件）绝不能判为钩子已死", () =>
        {
            // 真实日志里的形状：钩子最后一次事件在 15554 ms 之前（当时人还没开始打字），
            // 此刻刚到达 1 个 Raw 事件 —— Raw 领先 15.5 秒，但只有 1 个事件。
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(
                now,
                hookReferenceMs: now - 15_554,
                rawLastMs: now,
                rawEventsSinceHook: 1,
                silenceThresholdMs: Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.RawAheadButThin, decision.Verdict,
                "空闲后首次按键的形态必须被识别为『证据不足』");
            Assert.False(decision.ShouldReinstall, "证据不足时不得重装");
            Assert.Equal(15_554L, decision.RawLeadMs, "领先时长应如实报告，便于日志判读");
        });

        yield return new TestCase("存活判定：一次按键的 down+up（2 个 Raw 事件）仍不足以定罪", () =>
        {
            // 一次按键产生两个事件，两者都可能抢在钩子回调之前；2 个事件仍可能是同一次竞态。
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(now, now - 68_695, now, rawEventsSinceHook: 2, Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.RawAheadButThin, decision.Verdict,
                "两个事件仍不足以判定钩子失效");
            Assert.False(decision.ShouldReinstall, "2 个事件不得触发重装");
        });

        yield return new TestCase("存活判定：Raw 持续活动且累积到 3 个事件才判为钩子已死", () =>
        {
            // 这是 Phase B（人为摘除钩子）的形状：Raw 一直在收事件，钩子一个都没收到。
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(now, now - 5_006, now, rawEventsSinceHook: 3, Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.HookDead, decision.Verdict,
                "3 个事件且领先超过阈值时必须判定钩子失效");
            Assert.True(decision.ShouldReinstall, "判定钩子已死时必须重装");
        });

        yield return new TestCase("存活判定：真实摘除场景（322 个事件）必须判定钩子已死", () =>
        {
            // 与 docs/M1-ACCEPTANCE.md Phase B 复测完全一致的数值。
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(now, now - 5_006, now, rawEventsSinceHook: 322, Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.HookDead, decision.Verdict, "大量事件必须判定钩子已死");
            Assert.Equal(5_006L, decision.HookAgeMs, "静默时长应如实报告");
        });

        yield return new TestCase("存活判定：整机空闲（两条通道都旧）不做任何判定", () =>
        {
            // 关键：Raw 也静默时，说明根本没有人按键，不存在"钩子漏看"这回事。
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(now, now - 20_000, now - 20_000, rawEventsSinceHook: 0, Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.NoSignal, decision.Verdict, "整机空闲时不应判定");
            Assert.False(decision.ShouldReinstall, "整机空闲时不得重装");
        });

        yield return new TestCase("存活判定：Raw 领先不足一个阈值时不判定", () =>
        {
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(now, now - 4_999, now, rawEventsSinceHook: 50, Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.NoSignal, decision.Verdict,
                "领先 4999 ms 未超过 5000 ms 阈值，属于正常抖动");
        });

        yield return new TestCase("存活判定：领先恰好等于阈值时不判定（判据是严格大于）", () =>
        {
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(now, now - 5_000, now, rawEventsSinceHook: 50, Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.NoSignal, decision.Verdict, "边界值不得判定为失效");
        });

        yield return new TestCase("存活判定：Raw 略旧但仍新鲜时，只要领先够且事件够，仍应判定", () =>
        {
            // Raw 的最新事件发生在 1 秒前（仍在阈值内），钩子最后一次事件在 8 秒前。
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(now, now - 8_000, now - 1_000, rawEventsSinceHook: 10, Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.HookDead, decision.Verdict,
                "Raw 通道仍新鲜且领先 7 秒、事件充足，应判定钩子已死");
            Assert.Equal(1_000L, decision.RawAgeMs, "Raw 通道年龄应如实报告");
        });

        yield return new TestCase("存活判定：任一通道尚未就绪时不判定", () =>
        {
            long now = 1_000_000;

            Assert.Equal(ChannelLiveness.LivenessVerdict.NoSignal,
                ChannelLiveness.Decide(now, -1, now, 5, Threshold).Verdict, "钩子从未有过事件时不应判定");

            Assert.Equal(ChannelLiveness.LivenessVerdict.NoSignal,
                ChannelLiveness.Decide(now, now - 10_000, -1, 5, Threshold).Verdict, "Raw 从未有过事件时不应判定");
        });

        yield return new TestCase("存活判定：判为钩子已死的前提是领先与事件数同时满足", () =>
        {
            long now = 1_000_000;

            // 领先够、事件不够 → 不判死（这正是旧规则的漏洞）。
            Assert.NotEqual(ChannelLiveness.LivenessVerdict.HookDead,
                ChannelLiveness.Decide(now, now - 60_000, now, ChannelLiveness.MinimumRawEventsSinceHook - 1, Threshold).Verdict,
                "事件数不足时不得判死");

            // 事件够、领先不够 → 不判死。
            Assert.NotEqual(ChannelLiveness.LivenessVerdict.HookDead,
                ChannelLiveness.Decide(now, now - 1_000, now, ChannelLiveness.MinimumRawEventsSinceHook, Threshold).Verdict,
                "领先不足时不得判死");

            // 两者都满足 → 判死。
            Assert.Equal(ChannelLiveness.LivenessVerdict.HookDead,
                ChannelLiveness.Decide(now, now - 10_000, now, ChannelLiveness.MinimumRawEventsSinceHook, Threshold).Verdict,
                "两者都满足时必须判死");
        });

        yield return new TestCase("存活判定：无映射 Raw 报文（vk=0x00/0xFF）不算『输入在流动』", () =>
        {
            // 固化 2026-09-15 16:22 抓到的连环误判根因：单引擎 90 秒里 Raw 4812 vs 钩子 2406，
            // 差的 2406 个事件全是 vk=0xFF 的无映射报文（约 27/秒持续到来）。它们永远变不成键盘事件，
            // 若算作存活证据，用户一停手就会被判成"钩子已死"。
            Assert.False(ChannelLiveness.CanReachHook(0xFF), "vk=0xFF 的无映射报文不得作为存活证据");
            Assert.False(ChannelLiveness.CanReachHook(0x00), "vk=0x00 不得作为存活证据");
            Assert.True(ChannelLiveness.CanReachHook(0x27), "Right 键应当算作存活证据");
            Assert.True(ChannelLiveness.CanReachHook(0x41), "字母键应当算作存活证据");
            Assert.True(ChannelLiveness.CanReachHook(0xA0), "Shift 这类修饰键应当算作存活证据");
        });

        yield return new TestCase("存活判定：窗口口径 —— 计数只认『钩子静默超过阈值之后』到达的事件", () =>
        {
            // 固化 2026-09-15 16:12–16:17 连环误判的根因：若把"钩子静默头 5 秒里到达的事件"也计入，
            // 计数会被提前充满，之后任意一次按键都会定罪。口径由 InputHost 保证（窗口未打开即清零），
            // 纯策略这一侧只认"窗口内 ≥3 个事件"。
            long now = 1_000_000;

            Assert.Equal(ChannelLiveness.LivenessVerdict.RawAheadButThin,
                ChannelLiveness.Decide(now, now - 6_000, now, 1, Threshold).Verdict, "窗口内 1 个事件不得定罪");
            Assert.Equal(ChannelLiveness.LivenessVerdict.RawAheadButThin,
                ChannelLiveness.Decide(now, now - 6_000, now, 2, Threshold).Verdict, "窗口内 2 个事件不得定罪");
            Assert.Equal(ChannelLiveness.LivenessVerdict.HookDead,
                ChannelLiveness.Decide(now, now - 6_000, now, 3, Threshold).Verdict, "窗口内 3 个事件应当定罪");
        });

        yield return new TestCase("存活判定：安装刚刚完成（基准被重置）时不会立刻误判", () =>
        {
            // 重装后基准被置为安装时刻；此刻若有一个 Raw 事件到达，领先极小，绝不能连环重装。
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(now, now, now, rawEventsSinceHook: 0, Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.NoSignal, decision.Verdict, "刚重装完不应再次判定失效");
            Assert.False(decision.ShouldReinstall, "刚重装完不得连环重装");
        });

        // ---------- 2026-09-23 真机复盘的加固（6 天 5 次触发，见 docs/ROADMAP.md 第十一节） ----------

        yield return new TestCase("存活判定：输入桌面不是我们的（锁屏/UAC）时，任何证据都不足以定罪", () =>
        {
            // 真机日志（2026-09-19 20:38:14）：判定前 2 秒前台是 LockApp（锁屏），
            // 用户按的空格落在安全桌面上 —— 那种输入本来就不会送给普通桌面的低级钩子。
            // 证据"看起来很足"（静默 201 秒、3 个事件、领先 201 秒），但一条都不成立。
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(
                now, hookReferenceMs: now - 201_654, rawLastMs: now, rawEventsSinceHook: 30,
                silenceThresholdMs: Threshold, firstRawEventSinceHookMs: now - 9_000,
                inputOnOurDesktop: false);

            Assert.Equal(ChannelLiveness.LivenessVerdict.SessionNotOurs, decision.Verdict,
                "输入不在我们的桌面上时不得判定钩子失效");
            Assert.False(decision.ShouldReinstall, "锁屏/UAC 期间绝不能重装");
        });

        yield return new TestCase("存活判定：回到电脑前的『一次突发』不得定罪（真机 5 次的形状）", () =>
        {
            // 真机 5 次触发的共同形状：安静期后头 3 个事件在 200–500 ms 内到达，看门狗在第 3 个上就重装。
            // 而钩子真死的场景里用户会继续打字，分歧自然越过 MinimumDivergenceSpanMs。
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(
                now, hookReferenceMs: now - 48_672, rawLastMs: now, rawEventsSinceHook: 3,
                silenceThresholdMs: Threshold, firstRawEventSinceHookMs: now - 186);

            Assert.Equal(ChannelLiveness.LivenessVerdict.RawAheadTooBrief, decision.Verdict,
                "一次突发不构成证据（分歧必须持续）");
            Assert.False(decision.ShouldReinstall, "突发不得触发重装");
            Assert.Equal(186L, decision.DivergenceSpanMs, "分歧时长要如实报告，便于日志判读");
        });

        yield return new TestCase("存活判定：分歧持续下去仍然会定罪（真死不能被加固放过）", () =>
        {
            long now = 1_000_000;

            Assert.Equal(ChannelLiveness.LivenessVerdict.HookDead,
                ChannelLiveness.Decide(now, now - 60_000, now, 3, Threshold,
                    firstRawEventSinceHookMs: now - ChannelLiveness.MinimumDivergenceSpanMs).Verdict,
                "分歧恰好达到下限即应定罪（判据是 >=）");

            Assert.Equal(ChannelLiveness.LivenessVerdict.HookDead,
                ChannelLiveness.Decide(now, now - 60_000, now, 12, Threshold,
                    firstRawEventSinceHookMs: now - 8_000).Verdict,
                "持续打字 8 秒必然定罪");

            Assert.Equal(ChannelLiveness.LivenessVerdict.RawAheadTooBrief,
                ChannelLiveness.Decide(now, now - 60_000, now, 12, Threshold,
                    firstRawEventSinceHookMs: now - (ChannelLiveness.MinimumDivergenceSpanMs - 1)).Verdict,
                "差 1 毫秒不到下限仍不定罪（边界要钉住）");
        });

        yield return new TestCase("存活判定：没提供分歧时长时维持原判据（老调用方不被静默改变行为）", () =>
        {
            long now = 1_000_000;
            var decision = ChannelLiveness.Decide(now, now - 6_000, now, 3, Threshold);

            Assert.Equal(ChannelLiveness.LivenessVerdict.HookDead, decision.Verdict,
                "未提供分歧时长（-1）时不施加持续时间要求");
            Assert.Equal(-1L, decision.DivergenceSpanMs, "未知就如实报 -1，不要编一个 0");
        });

        yield return new TestCase("输入桌面状态机：离开 → 回来（够久）必须主动重装一次", () =>
        {
            // 09-22 那次失明 48.7 秒：输入桌面离开期间我们观察不到钩子状态，回来时必须重装并清状态。
            long awaySince = -1;
            long now = 1_000_000;

            Assert.Equal(InputDesktopAction.None,
                InputDesktopWatch.Observe(isOurs: true, now, ref awaySince), "一直在我们这边 → 什么都不做");

            now += 500;
            Assert.Equal(InputDesktopAction.MarkedAway,
                InputDesktopWatch.Observe(isOurs: false, now, ref awaySince), "第一次发现离开 → 记录");
            Assert.Equal(now, awaySince, "离开时刻要记下来（回来时用来判断离开了多久）");

            now += 300;
            Assert.Equal(InputDesktopAction.None,
                InputDesktopWatch.Observe(isOurs: false, now, ref awaySince), "持续离开期间不重复报告");

            now += 47_872;
            Assert.Equal(InputDesktopAction.ReturnedReinstall,
                InputDesktopWatch.Observe(isOurs: true, now, ref awaySince), "离开 48 秒后回来 → 主动重装");
            Assert.Equal(-1L, awaySince, "回来后状态复位");

            Assert.Equal(InputDesktopAction.None,
                InputDesktopWatch.Observe(isOurs: true, now, ref awaySince), "复位后不再重复重装");
        });

        yield return new TestCase("输入桌面状态机：探测抖动（离开不到门槛）不重装", () =>
        {
            long awaySince = -1;
            long now = 1_000_000;

            InputDesktopWatch.Observe(isOurs: false, now, ref awaySince);
            now += InputDesktopWatch.MinimumAwayMs - 1;

            Assert.Equal(InputDesktopAction.None,
                InputDesktopWatch.Observe(isOurs: true, now, ref awaySince), "抖动不该触发重装");

            // 恰好达到门槛：算真的离开过。
            InputDesktopWatch.Observe(isOurs: false, now, ref awaySince);
            now += InputDesktopWatch.MinimumAwayMs;
            Assert.Equal(InputDesktopAction.ReturnedReinstall,
                InputDesktopWatch.Observe(isOurs: true, now, ref awaySince), "恰好达到门槛即算离开过");
        });
    }
}
