using System.Text.Json;
using Kmt.Core.Config;
using Kmt.Core.Keys;
using Kmt.Core.Triggers;
using Kmt.Infrastructure.Config;
using Kmt.Infrastructure.Diagnostics;
using Kmt.Infrastructure.Input;

namespace Kmt.Stability.Harness;

/// <summary>
/// M1 验收工具：对着正在运行的引擎注入合成按键，核对"触发次数 = 注入次数"，
/// 并在引擎开启 <c>--simulate-hook-drop</c> 时验证看门狗能否自愈。
///
/// 用法参见 <see cref="Usage"/>；退出码 0 表示通过，1 表示不通过，2 表示用法错误。
/// </summary>
internal static class Program
{
    private const int ExitPass = 0;
    private const int ExitFail = 1;
    private const int ExitUsage = 2;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? ExitUsage : ExitPass;
        }

        string command = args[0];
        var options = HarnessOptions.Parse(args.Skip(1).ToArray());
        if (options.Error is not null)
        {
            Console.WriteLine("参数错误：" + options.Error);
            Console.WriteLine();
            Console.WriteLine(Usage);
            return ExitUsage;
        }

        try
        {
            return command switch
            {
                "verify" => Verify(options),
                "stress" => Stress(options),
                "watchdog" => Watchdog(options),
                "liveness" => Liveness(options),
                "stuckkey" => StuckKey(options),
                "ipc" => IpcCases.Run(options.ConfigDirectory, options.Profile, options.IpcCase, options.TimeoutSeconds),
                "selftest" => WriteEngineSelfTest.Run(options.ConfigDirectory),
                "layout" => LayoutCheck.Run(options.ConfigDirectory),
                "store" => ConfigStoreTests.Run(options.ConfigDirectory),
                "plugins" => PluginAndActionTests.Run(options.ConfigDirectory),
                "catalog" => ShippedPluginTests.Run(options.ConfigDirectory),
                "metrics" => MetricsTests.Run(),
                "seams" => SeamTests.Run(options.ConfigDirectory),
                "history" => HistoryTests.Run(options.ConfigDirectory),
                "report" => Report(options),
                _ => Unknown(command),
            };
        }
        catch (Exception ex)
        {
            Console.WriteLine("执行失败：" + ex.Message);
            return ExitFail;
        }
    }

    private static int Unknown(string command)
    {
        Console.WriteLine("未知命令：" + command);
        Console.WriteLine();
        Console.WriteLine(Usage);
        return ExitUsage;
    }

    /// <summary>
    /// 打印运行摘要。由控制台程序来做这件事，是为了避开"Windows 子系统 exe 的输出无法被脚本捕获"
    /// 以及沙箱不允许重定向句柄的问题。
    /// </summary>
    private static int Report(HarnessOptions options)
    {
        var status = LoadStatus(options);
        if (status is null)
        {
            Console.WriteLine($"未找到状态文件：{options.StatusFilePath}（引擎尚未在本实例名下运行过）");
            return ExitFail;
        }

        Console.WriteLine(status.ToReport());
        Console.WriteLine(SessionHistoryStore.Summarize(
            options.ConfigDirectory, options.Profile,
            SessionHistoryStore.Read(options.ConfigDirectory, options.Profile)));
        Console.WriteLine($"状态文件        : {options.StatusFilePath}");
        Console.WriteLine($"日志目录        : {Path.Combine(options.ConfigDirectory, "logs")}");
        return ExitPass;
    }

    private static int Verify(HarnessOptions options)    {
        var status = LoadStatus(options);
        if (status is null) return Fail($"读不到引擎状态文件：{options.StatusFilePath}（引擎未运行？）");

        PrintStatusBrief(status);

        bool ok = true;
        if (IsStale(status)) { Console.WriteLine("[失败] 状态文件已过期，引擎可能不在运行"); ok = false; }
        if (!status.HookInstalled) { Console.WriteLine("[失败] 钩子未安装"); ok = false; }
        if (!status.ConfigHealthy) { Console.WriteLine("[失败] 配置处于异常/只读状态：" + status.ConfigError); ok = false; }
        if (status.CompiledMacroCount == 0) { Console.WriteLine("[警告] 没有可用宏，压测将无事可做"); }
        if (!status.AcceptInjectedInput) { Console.WriteLine("[失败] 引擎未开启 --allow-injected，注入的按键会被忽略"); ok = false; }

        Console.WriteLine(ok ? "verify：通过" : "verify：不通过");
        return ok ? ExitPass : ExitFail;
    }

    /// <summary>
    /// 验收标准第 5 条：人为制造"丢 keyup"造成的卡键风险，验证引擎的状态恢复能力。
    ///
    /// 步骤：
    ///   1. 注入一个多余的按键按下且**不释放**（模拟钩子漏掉一次 keyup）；
    ///   2. 注入组合键 —— 严格匹配要求按下集合完全一致，因此这一击**应当被阻断**（把危害变成可复现的事实）；
    ///   3. 等待引擎清空输入状态（引擎需以 --simulate-hook-drop 启动，由看门狗触发重置）；
    ///   4. 再次注入组合键 —— **应当恢复正常触发**（残留状态不再污染输入）；
    ///   5. 清理：释放残留按键。
    /// </summary>
    private static int StuckKey(HarnessOptions options)
    {
        var status = LoadStatus(options);
        if (status is null) return Fail($"读不到引擎状态文件：{options.StatusFilePath}（引擎未运行？）");

        PrintStatusBrief(status);

        if (!status.AcceptInjectedInput) return Fail("引擎未开启 --allow-injected：注入的按键会被忽略。");
        if (!status.HookInstalled) return Fail("钩子未安装，无法验证。");
        if (IsStale(status)) return Fail("状态文件已过期，引擎可能不在运行。");

        var spec = ResolveHotkey(options, status);
        if (spec is null) return Fail("无法确定要注入的热键：配置里没有可用宏，也没有用 --hotkey 指定。");

        if (spec.Value.PartialMatch)
        {
            Console.WriteLine("[注意] 该宏是非完全匹配，残留按键不会阻断触发，步骤 2 的说服力有限（建议用严格匹配的宏）。");
        }

        int stuckKey = options.StuckKey;
        string hotkeyText = spec.Value.Text;
        long baselineTriggers = status.TriggersFired;
        long baselineResets = status.StateResets;

        Console.WriteLine($"目标热键        : {hotkeyText}");
        Console.WriteLine();

        Console.WriteLine($"步骤 1：注入 {KeyCatalog.Format(stuckKey)} 按下且不释放，模拟钩子漏掉一次 keyup");
        InputInjector.KeyDown(stuckKey);
        Thread.Sleep(300);

        Console.WriteLine("步骤 2：注入一次组合键 —— 预期被残留按键阻断");
        InjectOnce(spec.Value, options);
        var blockedStatus = WaitForSettle(options, baselineTriggers);
        bool blockedAsExpected = (blockedStatus?.TriggersFired ?? baselineTriggers) == baselineTriggers;
        Console.WriteLine(blockedAsExpected
            ? "  [符合预期] 未触发：残留按键确实会破坏严格匹配（这正是旧版卡键的成因）"
            : $"  [不符合预期] 意外触发了 {(blockedStatus?.TriggersFired ?? baselineTriggers) - baselineTriggers} 次");

        Console.WriteLine();
        Console.WriteLine("步骤 3：等待引擎清空输入状态（需以 --simulate-hook-drop 启动，由看门狗触发重置）");
        bool reset = WaitForStateReset(options, baselineResets);
        Console.WriteLine(reset
            ? "  [符合预期] 输入状态已被清空"
            : $"  [不符合预期] 超时未见状态重置（stateResets 仍为 {baselineResets}）");

        Console.WriteLine();
        Console.WriteLine($"步骤 4：释放残留按键 {KeyCatalog.Format(stuckKey)} 并等状态文件刷新");
        // 必须先释放：被按住的键会被键盘自动重复重新上报，引擎把它记回按下集合是**正确**行为
        // （键确实还按着）。这一释放动作对应现实中"用户松手"，之后才谈得上"状态不再污染输入"。
        InputInjector.KeyUp(stuckKey);
        var freshStatus = WaitForFreshStatus(options, LoadStatus(options) ?? status);
        long blockedTriggers = freshStatus?.TriggersFired ?? blockedStatus?.TriggersFired ?? baselineTriggers;

        Console.WriteLine();
        Console.WriteLine("步骤 5：再次注入同一组合键 —— 预期恢复正常触发");
        InjectOnce(spec.Value, options);
        var recoveredStatus = WaitForSettle(options, blockedTriggers);
        long recoveredTriggers = (recoveredStatus?.TriggersFired ?? blockedTriggers) - blockedTriggers;
        bool recovered = recoveredTriggers == 1;
        Console.WriteLine(recovered
            ? "  [符合预期] 触发 1 次：残余状态未再污染输入"
            : $"  [不符合预期] 触发 {recoveredTriggers} 次（期望 1 次）");

        Console.WriteLine();
        bool ok = blockedAsExpected && reset && recovered;
        Console.WriteLine(ok
            ? "stuckkey：通过（丢 keyup 会阻断触发，但状态恢复后输入不再被污染）"
            : "stuckkey：不通过");
        return ok ? ExitPass : ExitFail;
    }

    /// <summary>
    /// 注入一次组合键。顺序型热键必须"先按住保持键、再依次敲步骤键"，
    /// 把所有键同时按下是驱动不了的 —— 而使用者的真实配置绝大多数是顺序型。
    /// </summary>
    private static void InjectOnce((string Text, List<int> Keys, bool Sequential, bool PartialMatch) spec, HarnessOptions options)
    {
        if (spec.Sequential)
        {
            var held = new List<int>();
            var steps = new List<int>();
            foreach (int key in spec.Keys)
            {
                if (KeyCatalog.IsModifier(key)) held.Add(key);
                else steps.Add(key);
            }

            InputInjector.HoldAndType(held, steps, holdMs: options.HoldMs, gapMs: options.GapMs);
            return;
        }

        InputInjector.Chord(spec.Keys, holdMs: options.HoldMs);
    }

    private static bool WaitForStateReset(HarnessOptions options, long baselineResets)
    {
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        DateTimeOffset lastWritten = default;

        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(1000);

            // 必须制造一点输入活动：看门狗的判据是"Raw Input 在活动、而钩子静默"，
            // 如果期间完全没有按键，就没有可比对的信号（现实中也一样，没人按键时无从判断钩子是否还活着）。
            InputInjector.Tap(KeyCatalog.VkF24, holdMs: 10);

            var current = LoadStatus(options);
            if (current is null) continue;
            if (current.WrittenAt == lastWritten) continue;
            lastWritten = current.WrittenAt;

            if (current.StateResets > baselineResets) return true;
        }

        return false;
    }

    /// <summary>
    /// 等状态文件刷新一次再取基线值：否则基线会落后于真实计数，把在途事件算进增量。
    /// </summary>
    private static StatusSnapshot? WaitForFreshStatus(HarnessOptions options, StatusSnapshot current, int maxSeconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(maxSeconds);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(300);
            var next = LoadStatus(options);
            if (next is not null && next.WrittenAt != current.WrittenAt) return next;
        }

        return LoadStatus(options);
    }

    private static int Stress(HarnessOptions options)
    {
        var status = LoadStatus(options);
        if (status is null) return Fail($"读不到引擎状态文件：{options.StatusFilePath}（引擎未运行？）");

        PrintStatusBrief(status);

        if (!status.AcceptInjectedInput)
            return Fail("引擎未开启 --allow-injected：注入的按键会被当作注入事件忽略，压测无意义。");
        if (!status.HookInstalled)
            return Fail("钩子未安装，无法压测。");
        if (IsStale(status))
            return Fail("状态文件已过期，引擎可能不在运行。");

        var spec = ResolveHotkey(options, status);
        if (spec is null) return Fail("无法确定要注入的热键：配置里没有可用宏，也没有用 --hotkey 指定。");

        Console.WriteLine($"注入热键        : {spec.Value.Text}（{spec.Value.Keys.Count} 个键 × {options.Count} 次）");

        // 基线必须取自"刷新过的"状态文件：状态文件有最长一个写入周期的滞后，
        // 直接拿刚读到的值当基线，会把基线之前就已产生、但尚未写入的事件算进增量里
        // （表现为"多出"若干个事件，从而得出错误的投递结论）。
        status = WaitForFreshStatus(options, status) ?? status;

        long baseline = status.TriggersFired;
        long baselineKeyEvents = status.KeyEvents;
        long baselineRawInputEvents = status.RawInputEvents;
        long baselineRawEventsWithoutVKey = status.RawEventsWithoutVKey;
        long baselineReinstalls = status.HookReinstalls;
        long baselineCallbacks = status.Callbacks;
        long baselineMatchRejections = status.MatchRejections;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var keys = spec.Value.Keys;

        for (int i = 0; i < options.Count; i++)
        {
            // 必须按热键的真实形态注入：顺序型热键是"先按住修饰键、再依次敲步骤键"，
            // 把所有键逐个按下再松开是驱动不了的（早期版本因此把使用者的序列热键误判为失效）。
            InjectOnce(spec.Value, options);

            if (options.GapMs > 0) Thread.Sleep(options.GapMs);
        }

        stopwatch.Stop();
        Console.WriteLine($"注入完成        : {options.Count} 次，用时 {stopwatch.ElapsedMilliseconds} ms");

        var final = WaitForSettle(options, baseline);
        if (final is null) return Fail("等待引擎计数收敛超时。");

        long fired = final.TriggersFired - baseline;
        long keyEvents = final.KeyEvents - baselineKeyEvents;
        long rawEvents = final.RawInputEvents - baselineRawInputEvents;

        // Raw 的计数里包含一类**钩子永远看不到**的报文：虚拟键盘/远控驱动发来的无映射报文
        // （vk=0x00/0xFF）。它们照常计入 RawInputEvents（统计口径），但不可能到达钩子 ——
        // 拿它们去比"钩子是不是漏看"会得出**假失败**。实测：soak 机 14 小时里有 1,274 条这样的报文
        // （约 1.5 条/分钟），一次几秒的压测窗口里撞上一条的概率并不低。
        long rawReachable = rawEvents - (final.RawEventsWithoutVKey - baselineRawEventsWithoutVKey);
        long reinstalls = final.HookReinstalls - baselineReinstalls;

        // 每个组合键产生 2×按键数 个事件（每键一次按下、一次释放）。
        long expectedKeyEvents = (long)options.Count * keys.Count * 2;

        Console.WriteLine();
        Console.WriteLine("===== 压测结果 =====");
        Console.WriteLine($"注入次数        : {options.Count}");
        Console.WriteLine($"触发次数        : {fired}");
        Console.WriteLine($"丢触发          : {options.Count - fired}");
        Console.WriteLine($"按键事件增量    : {keyEvents}（期望 {expectedKeyEvents}）");
        Console.WriteLine($"Raw Input 增量  : {rawEvents}（其中钩子不可能看到 {rawEvents - rawReachable} 条无映射报文 → 可比对 {rawReachable}）");
        Console.WriteLine($"最长回调耗时    : {final.MaxCallbackMicros:F0} 微秒");
        Console.WriteLine($"回调 p99 上界   : {FormatPercentile(final, 0.99)}");
        Console.WriteLine($"慢回调次数      : {final.SlowCallbacks}");
        Console.WriteLine($"钩子重装次数    : {reinstalls}");
        Console.WriteLine();

        bool ok = true;

        // 判据 1：钩子不得漏看事件。**方向很重要**：
        //   Raw 多于钩子 → 钩子漏看了事件（危险，钩子失明）；
        //   钩子多于 Raw → Raw 少计（无害，它只用于存活探测，不参与判定）。
        // 实测：注入含 Win 键的组合时 Raw 会明显少计（5000 个事件里少 1500），而钩子一个不漏。
        // 比对用的是"可能到达钩子的 Raw"（见上面的 rawReachable）。
        bool blindnessMismatch = rawReachable > keyEvents;
        if (blindnessMismatch)
        {
            Console.WriteLine($"[失败] 钩子漏看事件：可比对的 Raw Input 有 {rawReachable} 个键盘事件，钩子只看到 {keyEvents} 个（差 {rawReachable - keyEvents}）");
            ok = false;
        }
        else if (rawReachable < keyEvents)
        {
            Console.WriteLine($"[通过] 钩子未漏看任何事件（钩子 {keyEvents} ≥ 可比对 Raw {rawReachable}）");
            Console.WriteLine($"       Raw Input 少计 {keyEvents - rawReachable} 个：它只用于存活探测，少计无害；只有反过来才说明钩子漏看");
        }
        else
        {
            Console.WriteLine($"[通过] 钩子未漏看任何事件（钩子 {keyEvents} = 可比对 Raw {rawReachable}）");
        }

        // 判据 2：注入投递必须完整。SendInput 在输入队列被打满时会丢事件且不报错，
        // 这属于测量工具的问题，不是引擎的问题，但必须分辨清楚，不能混进"丢触发"里。
        // 只有"事件缺失"才判失败 —— 多出的事件来自环境噪音（例如使用者真的按了键，或上一次探针的在途事件）。
        long missingEvents = expectedKeyEvents - keyEvents;
        long tolerance = options.Relaxed ? 16 : 0;
        if (missingEvents > tolerance)
        {
            Console.WriteLine($"[失败] 注入投递不完整：少 {missingEvents} 个按键事件。" +
                              "SendInput 报告成功但事件未进入系统，说明注入节奏超过了输入队列的承受能力 —— 请增大 --gap 后重测。");
            ok = false;
        }
        else if (missingEvents > 0)
        {
            Console.WriteLine($"[注意] 少了 {missingEvents} 个按键事件（小样本边界效应，非引擎丢失）");
        }
        else if (keyEvents > expectedKeyEvents)
        {
            Console.WriteLine($"[注意] 按键事件比预期多 {keyEvents - expectedKeyEvents} 个（环境噪音，例如真实按键），不影响判定");
        }

        // 判据 3：每次注入都必须恰好触发一次。
        long rejections = final.MatchRejections - baselineMatchRejections;
        if (fired != options.Count && rejections > 0)
        {
            // 严格匹配要求"按下集合与必需键完全一致"。压测期间如果有人真的在打字，那些按键会混进
            // 按下集合，把注入的组合键顶掉 —— 引擎行为正确，是测试环境不安静。
            // 这种情况必须判定为"结论无效"，不能算成引擎丢触发（否则会把正确的行为当成缺陷）。
            Console.WriteLine();
            Console.WriteLine($"[结论无效] 注入 {options.Count} 次只触发 {fired} 次，但期间有 {rejections} 次判定" +
                              "是因为按下集合里混入了额外按键而放弃 —— 说明压测期间有并发真实输入（有人在打字）。");
            Console.WriteLine("           引擎的严格匹配行为正确；请在无人使用电脑时重跑，或改用部分匹配的夹具" +
                              "（acceptance.ps1 -PartialFixture）。");
            return 3;
        }

        if (fired != options.Count)
        {
            Console.WriteLine($"[失败] 触发次数与注入次数不一致：期望 {options.Count}，实际 {fired}，丢失 {options.Count - fired}");
            ok = false;
        }
        else
        {
            Console.WriteLine("[通过] 触发次数与注入次数完全一致，无丢触发");
        }

        // 判据 4：回调开销 —— 与 ARCHITECTURE 第九节一致：p99 < 5ms 且 max < 50ms。
        // 个别超过 5ms 的回调在存在 GC 与线程调度抖动的真实系统上难以完全避免，
        // 只要 p99 与 max 达标即可；这两个阈值本身来自"Windows 对低级钩子的超时上限为 1000ms"。
        double p99Micros = RuntimeCounters.EstimatePercentileMicros(final.CallbackBuckets, 0.99);
        bool p99Ok = p99Micros >= 0 && p99Micros < 5_000;
        bool maxOk = final.MaxCallbackMicros < 50_000;

        if (options.Relaxed && final.Callbacks - baselineCallbacks < 1_000)
        {
            // 逐热键冒烟验证时样本只有几十个，p99 在统计上没有意义。
            Console.WriteLine($"[注意] 回调样本仅 {final.Callbacks - baselineCallbacks} 个，跳过 p99 判定（最大 {final.MaxCallbackMicros:F0} 微秒）");
        }
        else if (!p99Ok)
        {
            Console.WriteLine($"[失败] 回调 p99 不达标：{FormatPercentile(final, 0.99)}（要求 < 5ms）");
            ok = false;
        }
        else if (!maxOk)
        {
            Console.WriteLine($"[失败] 回调最大值不达标：{final.MaxCallbackMicros:F0} 微秒（要求 < 50ms）");
            ok = false;
        }
        else
        {
            Console.WriteLine($"[通过] 回调开销达标：p99 {FormatPercentile(final, 0.99)}，最大 {final.MaxCallbackMicros:F0} 微秒（要求 p99 < 5ms、max < 50ms）");
        }

        if (final.SlowCallbacks > 0)
        {
            Console.WriteLine($"[注意] 有 {final.SlowCallbacks} 次回调超过 5 毫秒（已包含在 p99/max 判据里，不单独判失败）");
        }

        if (reinstalls > 0)
        {
            Console.WriteLine($"[注意] 压测期间钩子被重装 {reinstalls} 次，请查看日志确认原因");
        }

        return ok ? ExitPass : ExitFail;
    }

    /// <summary>
    /// 回归测试：长时间空闲后的第一次按键，不得把健康钩子误判为"已被系统摘除"。
    ///
    /// 背景（见 docs/M1-ACCEPTANCE.md「看门狗误判与修复」一节）：同一次击键里，WM_INPUT 有可能先于
    /// 钩子回调被处理，而旧规则只要"Raw 比钩子新超过阈值"就重装 —— 于是空闲后的第一次按键必然触发假重装。
    /// 实测日志里 6 次重装的"钩子静默"时长是 15554/68695/26176/8626/48004/24468 ms：若钩子真死了，
    /// 首个按键之后 5 秒内就该判定，不可能拖到 68 秒；而且判定发生在每个 Raw 事件上，
    /// 所以"静默 68 秒才判定"只可能是由那次空闲后的首个事件触发的。
    ///
    /// 判据：重装次数增量必须为 0；『看门狗误判抑制』增长即为修复生效的直接证据。
    /// 若抑制计数没有增长，说明本轮根本没复现出该竞态 —— 判为"结论无效"，不冒充实测通过。
    /// </summary>
    private static int Liveness(HarnessOptions options)
    {
        var status = LoadStatus(options);
        if (status is null) return Fail($"读不到引擎状态文件：{options.StatusFilePath}（引擎未运行？）");

        PrintStatusBrief(status);

        long baselineReinstalls = status.HookReinstalls;
        long baselineRaces = status.LivenessRacesIgnored;

        // 输入桌面探测自检（2026-09-23 新增）：它是"钩子是否真的失明"这条判定的前提 ——
        // 锁屏/UAC/会话切换期间输入本来就不会送给普通桌面的钩子，那时"钩子静默"不是证据。
        // P/Invoke 写错（名字取不到、句柄打不开）必须在这里立刻暴露，而不是等某次判定给出错误结论。
        InputDesktopState desktopState = InputDesktopProbe.ProbeCurrentInput(out string desktopName);
        Console.WriteLine();
        Console.WriteLine($"输入桌面探测    : {desktopName} → {desktopState}；" +
                          $"会话={(InputDesktopProbe.IsRemoteSession() ? "远程" : "本地")}");

        if (desktopName.Length == 0 || desktopName.StartsWith("(", StringComparison.Ordinal))
        {
            Console.WriteLine("[失败] 输入桌面探测拿不到桌面名字（P/Invoke 有问题）");
            return ExitFail;
        }

        if (desktopState == InputDesktopState.Unknown)
        {
            Console.WriteLine("[失败] 输入桌面探测不可用（打不开或取不到名字）：这一轮无法判定钩子存活，");
            Console.WriteLine("       引擎在这期间既不判定也不抑制（0.2.0 S4），验收结论无效（退出码 3）");
            return 3;
        }

        if (desktopState == InputDesktopState.NotOurs)
        {
            Console.WriteLine("[注意] 当前输入不在本会话桌面上（锁屏 / UAC / 远程会话？）：");
            Console.WriteLine("       引擎在这期间**不做**存活判定，因此本轮的『误判抑制增量』多半是 0 ——");
            Console.WriteLine("       那属于『结论无效』（退出码 3），不是修复失效。");
        }

        Console.WriteLine();
        if (options.Manual)
        {
            Console.WriteLine("手动模式：每轮请在提示出现后**真的按一次键盘**（任意键）。");
            Console.WriteLine("为什么必须手动：用 SendInput 注入时，低级钩子的回调是在调用 SendInput 的线程上");
            Console.WriteLine("同步执行的，Raw Input 反而落在后面 —— 注入永远复现不出『WM_INPUT 先于钩子回调』这个竞态。");
        }
        else
        {
            Console.WriteLine("自动模式（注入 F24）：只能验证『空闲+单键不会误重装』，通常**无法复现**该竞态，");
            Console.WriteLine("因此多半会以『结论无效』(退出码 3) 结束。要真正覆盖竞态请加 --manual 并手动按键。");
        }

        Console.WriteLine($"开始 {options.Count} 轮『空闲 {options.IdleSeconds} 秒 → 敲一次键』……");

        for (int round = 1; round <= options.Count; round++)
        {
            Thread.Sleep(options.IdleSeconds * 1000);

            long keyEventsBefore = LoadStatus(options)?.KeyEvents ?? 0;
            if (!PressOnce(options, keyEventsBefore))
            {
                Console.WriteLine($"[失败] 第 {round} 轮在 {options.TimeoutSeconds} 秒内没有等到真实按键");
                return ExitFail;
            }

            Thread.Sleep(2000);

            var current = LoadStatus(options);
            if (current is null) return Fail("状态文件在测试期间消失（引擎退出了？）");

            Console.WriteLine(
                $"  第 {round} 轮：钩子安装/重装 {current.HookInstalls}/{current.HookReinstalls}；" +
                $"误判抑制 {current.LivenessRacesIgnored}；突发抑制 {current.LivenessBriefIgnored}；" +
                $"会话抑制 {current.LivenessSessionIgnored}；输入桌面离开/回来 {current.InputDesktopAway}/{current.InputDesktopReturns}；" +
                $"距上次钩子事件 {current.MillisecondsSinceLastHookEvent} ms");

            if (current.HookReinstalls > baselineReinstalls)
            {
                Console.WriteLine();
                Console.WriteLine("[失败] 空闲后的第一次按键把健康钩子误判为已摘除，并触发了重装");
                Console.WriteLine("       存活判定缺少『足够的 Raw 事件』这一必要条件：单次 WM_INPUT 先到不算证据。");
                return ExitFail;
            }

            if (!current.HookInstalled)
            {
                Console.WriteLine("[失败] 测试期间钩子处于未安装状态");
                return ExitFail;
            }
        }

        var final = LoadStatus(options);
        long reinstallDelta = (final?.HookReinstalls ?? baselineReinstalls) - baselineReinstalls;
        long raceDelta = (final?.LivenessRacesIgnored ?? baselineRaces) - baselineRaces;

        Console.WriteLine();
        Console.WriteLine("===== 存活判定回归结果 =====");
        Console.WriteLine($"重装次数增量    : {reinstallDelta}（必须为 0）");
        Console.WriteLine($"误判抑制增量    : {raceDelta}（>0 说明这些时刻被正确判为『证据不足』）");
        Console.WriteLine($"突发抑制        : {final?.LivenessBriefIgnored ?? 0}（一次突发不构成证据，属正常）");
        Console.WriteLine($"会话抑制        : {final?.LivenessSessionIgnored ?? 0}（锁屏/UAC/会话切换期间不判定）");
        Console.WriteLine($"输入桌面离开/回来: {final?.InputDesktopAway ?? 0} / {final?.InputDesktopReturns ?? 0}");
        Console.WriteLine($"测试后钩子在装  : {(final?.HookInstalled == true ? "是" : "否")}");

        // 状态文件必须带上这几个新计数：它们是判读"这次重装到底是误判还是真有成因"的唯一依据，
        // 缺了就等于把证据丢了（判读口径见 docs/ROADMAP.md 第十一节）。
        if (!StatusFileHasKeys(options, "livenessBriefIgnored", "livenessSessionIgnored", "inputDesktopAway", "inputDesktopReturns"))
        {
            Console.WriteLine("[失败] 状态文件缺少新增的存活判定计数（livenessBriefIgnored / livenessSessionIgnored / inputDesktopAway / inputDesktopReturns）");
            return ExitFail;
        }

        if (raceDelta <= 0)
        {
            Console.WriteLine();
            Console.WriteLine("[结论无效] 本轮没有观测到『WM_INPUT 先于钩子回调』的竞态，抑制计数未增长。");
            Console.WriteLine("           没有误重装是事实，但本轮并未真正覆盖该竞态：请增加轮数或加长 --idle 后重跑。");
            return 3;
        }

        Console.WriteLine("[通过] 空闲后的首次按键没有被误判为钩子失效");
        return ExitPass;
    }

    /// <summary>
    /// 让"空闲后的第一次按键"发生：手动模式下等真人按键（这才是能复现竞态的真实输入），
    /// 自动模式下注入一次 F24（只能覆盖"不会误重装"，复现不出竞态）。
    /// </summary>
    private static bool PressOnce(HarnessOptions options, long keyEventsBefore)
    {
        if (!options.Manual)
        {
            InputInjector.Tap(KeyCatalog.VkF24, holdMs: options.HoldMs);
            return true;
        }

        Console.WriteLine($"        >> 请现在按一次键盘（任意键），最多等 {options.TimeoutSeconds} 秒……");
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);

        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(250);
            var current = LoadStatus(options);
            if (current is not null && current.KeyEvents > keyEventsBefore) return true;
        }

        return false;
    }

    private static int Watchdog(HarnessOptions options)    {
        var status = LoadStatus(options);
        if (status is null) return Fail($"读不到引擎状态文件：{options.StatusFilePath}（引擎未运行？）");

        PrintStatusBrief(status);

        long baselineReinstalls = status.HookReinstalls;
        Console.WriteLine();
        Console.WriteLine("等待看门狗发现钩子失效并自愈……（引擎需以 --simulate-hook-drop 启动）");

        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        StatusSnapshot? recovered = null;

        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(1000);
            var current = LoadStatus(options);
            if (current is null) continue;

            // 触发一次注入，让 Raw Input 有活动，从而让看门狗有机会判定"钩子静默"。
            InputInjector.Tap(KeyCatalog.VkF24, holdMs: 10);

            if (current.HookReinstalls > baselineReinstalls && current.HookInstalled && current.StateResets > 0)
            {
                recovered = current;
                break;
            }
        }

        if (recovered is null)
        {
            Console.WriteLine("[失败] 在超时时间内没有观察到『钩子重装 + 输入状态重置』");
            Console.WriteLine("       可能原因：引擎未使用 --simulate-hook-drop；或 Raw Input 没有收到活动（看门狗无从判定）。");
            return ExitFail;
        }

        Console.WriteLine();
        Console.WriteLine("===== 自愈结果 =====");
        Console.WriteLine($"钩子重装次数    : {recovered.HookReinstalls}（基线 {baselineReinstalls}）");
        Console.WriteLine($"输入状态重置    : {recovered.StateResets}");
        Console.WriteLine($"钩子已恢复安装  : {(recovered.HookInstalled ? "是" : "否")}");
        Console.WriteLine("[通过] 看门狗发现了钩子失效，并完成重装与状态清理");

        // 恢复后再压一轮，确认确实能继续工作。
        Console.WriteLine();
        Console.WriteLine("恢复后复测压测……");
        var stressOptions = options with { Count = Math.Min(options.Count, 200) };
        return Stress(stressOptions);
    }

    /// <summary>
    /// 等待引擎计数收敛。
    ///
    /// 关键细节：状态文件是按固定间隔写的（默认 5 秒），所以"两次读取之间数值没变"**不能**说明已经收敛，
    /// 只能说明文件还没刷新。必须要求 <c>WrittenAt</c> 前进过，再比较计数。
    /// 之前的实现就是因为这一点把 187 次触发误读成 145 次，凭空造出"丢触发"。
    /// </summary>
    private static StatusSnapshot? WaitForSettle(HarnessOptions options, long baseline)
    {
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        StatusSnapshot? last = null;
        DateTimeOffset lastWritten = default;
        long lastFired = -1;
        int stableWrites = 0;

        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(500);
            last = LoadStatus(options);
            if (last is null) continue;

            if (last.WrittenAt == lastWritten) continue;   // 状态文件尚未刷新
            lastWritten = last.WrittenAt;

            if (last.TriggersFired == lastFired)
            {
                stableWrites++;
                if (stableWrites >= 2) return last;        // 连续两次刷新都没有增长，才算收敛
            }
            else
            {
                stableWrites = 0;
                lastFired = last.TriggersFired;
            }

            if (last.TriggersFired - baseline >= options.Count) return last;
        }

        return last;
    }

    private static (string Text, List<int> Keys, bool Sequential, bool PartialMatch)? ResolveHotkey(HarnessOptions options, StatusSnapshot status)
    {
        var store = new ConfigStore(options.ConfigDirectory);
        var loaded = store.Load();

        if (!string.IsNullOrWhiteSpace(options.Hotkey))
        {
            if (!HotkeyParser.TryParseKeys(options.Hotkey, out var keys, out string? error))
                throw new InvalidOperationException("--hotkey 无法解析：" + error);

            // 若配置里有同名热键，沿用它的触发模式与匹配语义：顺序型热键必须按"按住 + 依次敲"来注入，
            // 否则会把它当成全按组合键，测出来的失败是注入方式不对，而不是引擎有问题。
            var match = loaded.Document.AllMacros().FirstOrDefault(m =>
                string.Equals(m.Trigger.Hotkey, options.Hotkey, StringComparison.OrdinalIgnoreCase));

            bool sequential = options.Sequential ||
                              (match is not null && string.Equals(match.Trigger.Mode, "sequence", StringComparison.OrdinalIgnoreCase));
            bool partial = match?.Trigger.PartialMatch ?? false;

            return (options.Hotkey, keys, sequential, partial);
        }

        // 从引擎配置里挑第一条可用的宏，用它的触发条件来注入。
        foreach (var entry in loaded.Document.AllMacros())
        {
            if (!entry.Enabled) continue;
            if (!HotkeyParser.TryParseKeys(entry.Trigger.Hotkey, out var keys, out _)) continue;
            if (keys.Count == 0) continue;

            bool sequential = string.Equals(entry.Trigger.Mode, "sequence", StringComparison.OrdinalIgnoreCase);
            return (entry.Trigger.Hotkey, keys, sequential || options.Sequential, entry.Trigger.PartialMatch);
        }

        return null;
    }

    private static StatusSnapshot? LoadStatus(HarnessOptions options) => StatusSnapshot.TryLoad(options.StatusFilePath);

    /// <summary>
    /// 状态**文件**里是否真的有这几个键（不看反序列化后的默认值 —— 缺字段也会读成 0）。
    /// 用来钉住"新增计数必须落到状态文件上"，否则真机上就没有判读依据了。
    /// </summary>
    private static bool StatusFileHasKeys(HarnessOptions options, params string[] keys)
    {
        try
        {
            if (!File.Exists(options.StatusFilePath)) return false;

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(options.StatusFilePath));
            foreach (string key in keys)
            {
                if (!document.RootElement.TryGetProperty(key, out _)) return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 状态文件超过该秒数没有更新，就认为引擎已经不在运行 —— 否则会拿一份陈旧快照得出错误结论。
    /// </summary>
    private const int StatusStaleSeconds = 20;

    private static bool IsStale(StatusSnapshot status) =>
        (DateTimeOffset.Now - status.WrittenAt).TotalSeconds > StatusStaleSeconds;

    private static void PrintStatusBrief(StatusSnapshot status)
    {
        Console.WriteLine("===== 引擎当前状态 =====");
        Console.WriteLine($"实例            : {status.Profile}");
        Console.WriteLine($"已运行          : {status.UptimeSeconds:F0} 秒");
        Console.WriteLine($"状态文件时间    : {status.WrittenAt:HH:mm:ss}（{(DateTimeOffset.Now - status.WrittenAt).TotalSeconds:F0} 秒前写入）");
        Console.WriteLine($"钩子已安装      : {(status.HookInstalled ? "是" : "否")}");
        Console.WriteLine($"宏总数/可用     : {status.MacroCount} / {status.CompiledMacroCount}");
        Console.WriteLine($"触发次数        : {status.TriggersFired}");
        Console.WriteLine($"钩子安装/重装   : {status.HookInstalls} / {status.HookReinstalls}");
        Console.WriteLine($"接受注入按键    : {(status.AcceptInjectedInput ? "是" : "否")}");
        Console.WriteLine($"允许吞键        : {(status.AllowSwallow ? "是" : "否")}");
        if (IsStale(status))
        {
            Console.WriteLine($"[警告] 状态文件已 {((DateTimeOffset.Now - status.WrittenAt).TotalSeconds):F0} 秒未更新，引擎可能已退出");
        }
    }

    private static string FormatPercentile(StatusSnapshot status, double percentile)
    {
        if (status.CallbackBuckets.Length == 0 || status.CallbackBuckets.Sum() <= 0) return "(暂无回调)";
        double micros = RuntimeCounters.EstimatePercentileMicros(status.CallbackBuckets, percentile);
        return micros < 0 ? "超过 5000 微秒" : $"≤ {micros:F0} 微秒";
    }

    private static int Fail(string message)
    {
        Console.WriteLine("[失败] " + message);
        return ExitFail;
    }

    private const string Usage =
        """
        Kmt.Stability.Harness —— M1 稳定性验收工具

        用法：Kmt.Stability.Harness <命令> [选项]

        命令：
          verify      检查引擎是否在运行、钩子是否就绪、是否允许注入
          stress      注入 N 次热键，校验"触发次数 = 注入次数"，并汇报回调耗时与重装
          watchdog    等待看门狗发现钩子失效并自愈，随后再复测一轮
          liveness    回归测试：反复"空闲 N 秒 → 敲一次键"，健康的钩子不得被误判为重装（见 docs/M1-ACCEPTANCE.md）
          stuckkey    制造"丢 keyup"的卡键风险，验证引擎的状态恢复能力
          selftest    进程内托管引擎，跑 M2b 写路径自测（写入/拒绝/切换/磁盘是否被动过）
          layout      进程内构造真正的配置界面，检查布局（重叠/零尺寸/越界）
          store       配置存储自测（v4 拆分读写、原子写失败回滚、备份与孤儿文件）
          plugins     插件宿主与动作执行器自测（坏插件/超时/熔断/试运行）
          catalog     内置与示例动作插件自测（目录形状/校验/旧参数归并/执行走宿主能力）
          report      打印引擎运行摘要（读状态文件）

        选项：
          --config-dir <路径>   引擎配置目录（默认 %ProgramData%\KeyboardMacroTool）
          --profile <名称>      引擎实例名（默认 default）
          --count <次数>        注入次数，默认 10000；liveness 命令里表示轮数，默认 6
          --idle <秒>           liveness 里每轮的空闲时长，默认 8（必须大于钩子静默阈值 5 秒）
          --manual              liveness 里等真人按键而不是注入（竞态只在真实硬件输入下出现）
          --case <名称>         ipc 命令里只跑某个用例：handshake / version-mismatch / getstate / reload /
                                subscribe / bad-frame / acl / no-hook / shutdown
          --gap <毫秒>          每次注入之间的间隔，默认 20（不要低于 10：会打满输入队列导致投递丢失）
          --hold <毫秒>         单次组合键按下时长，默认 4
          --timeout <秒>        等待收敛/自愈的上限，默认 60
          --hotkey <文本>       指定注入的热键（默认取配置中第一条可用宏）
          --sequential          以顺序方式注入（默认按全按方式）
          --relaxed             逐热键冒烟档位：小样本的统计判据降级为提示，只硬判"每次注入都触发"
          --stuck-key <按键>    stuckkey 命令里制造残留的按键，默认 shift
        """;
}

/// <summary>压测参数。</summary>
internal sealed record HarnessOptions
{
    public string ConfigDirectory { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KeyboardMacroTool");

    public string Profile { get; init; } = "default";
    public int Count { get; init; } = 10_000;

    /// <summary>
    /// 每次注入之间的间隔。默认 20ms（约 30 次/秒）：既远快于人手，又不会打满 Windows 输入队列 ——
    /// 队列打满时 SendInput 会静默丢事件，那样测到的是 Windows 的行为而不是引擎的行为。
    /// </summary>
    public int GapMs { get; init; } = 20;

    public int HoldMs { get; init; } = 4;
    public int TimeoutSeconds { get; init; } = 60;
    public string? Hotkey { get; init; }
    public bool Sequential { get; init; }

    /// <summary>
    /// 逐热键冒烟验证档位：样本很少时，计数器采样错位、投递边界效应、p99 在统计上都没有意义，
    /// 这些一律降级为提示，只保留"每次注入都必须触发一次"这一硬判据。
    /// </summary>
    public bool Relaxed { get; init; }

    /// <summary>stuckkey 命令里用于模拟"丢 keyup"的残留按键（默认 Shift）。</summary>
    public int StuckKey { get; init; } = KeyCatalog.VkShift;

    /// <summary>liveness 命令里每轮的空闲秒数：必须大于引擎的钩子静默阈值（默认 5 秒）才有意义。</summary>
    public int IdleSeconds { get; init; } = 8;

    /// <summary>
    /// liveness 命令里改用"等真人按键"而不是注入。竞态（WM_INPUT 先于钩子回调）只在真实硬件输入下出现，
    /// 注入方式复现不出来，所以需要端到端验证时必须手动。
    /// </summary>
    public bool Manual { get; init; }

    /// <summary>ipc 命令要跑的单个用例（不填则跑全部）。</summary>
    public string? IpcCase { get; init; }

    public string? Error { get; init; }

    public string StatusFileName => Profile == "default" ? StatusSnapshot.DefaultFileName : $"status.{Profile}.json";

    public string StatusFilePath => Path.Combine(ConfigDirectory, StatusFileName);

    public static HarnessOptions Parse(string[] args)
    {
        var options = new HarnessOptions();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--sequential":
                    options = options with { Sequential = true };
                    break;
                case "--relaxed":
                    options = options with { Relaxed = true };
                    break;
                case "--manual":
                    options = options with { Manual = true };
                    break;
                case "--case":
                    if (!TryValue(args, ref i, out string ipcCase)) return options with { Error = "--case 需要用例名" };
                    options = options with { IpcCase = ipcCase };
                    break;
                case "--config-dir":
                    if (!TryValue(args, ref i, out string dir)) return options with { Error = "--config-dir 需要路径" };
                    options = options with { ConfigDirectory = dir };
                    break;
                case "--profile":
                    if (!TryValue(args, ref i, out string profile)) return options with { Error = "--profile 需要名称" };
                    options = options with { Profile = profile };
                    break;
                case "--count":
                    if (!TryValue(args, ref i, out string count) || !int.TryParse(count, out int n) || n <= 0)
                        return options with { Error = "--count 需要正整数" };
                    options = options with { Count = n };
                    break;
                case "--gap":
                    if (!TryValue(args, ref i, out string gap) || !int.TryParse(gap, out int gapMs) || gapMs < 0)
                        return options with { Error = "--gap 需要非负整数" };
                    options = options with { GapMs = gapMs };
                    break;
                case "--hold":
                    if (!TryValue(args, ref i, out string hold) || !int.TryParse(hold, out int holdMs) || holdMs < 0)
                        return options with { Error = "--hold 需要非负整数" };
                    options = options with { HoldMs = holdMs };
                    break;
                case "--timeout":
                    if (!TryValue(args, ref i, out string timeout) || !int.TryParse(timeout, out int seconds) || seconds <= 0)
                        return options with { Error = "--timeout 需要正整数" };
                    options = options with { TimeoutSeconds = seconds };
                    break;
                case "--hotkey":
                    if (!TryValue(args, ref i, out string hotkey)) return options with { Error = "--hotkey 需要文本" };
                    options = options with { Hotkey = hotkey };
                    break;
                case "--stuck-key":
                    if (!TryValue(args, ref i, out string stuckKey)) return options with { Error = "--stuck-key 需要按键名" };
                    if (!KeyCatalog.TryParseToken(stuckKey, out int stuckVirtualKey))
                        return options with { Error = "--stuck-key 无法识别的按键：" + stuckKey };
                    options = options with { StuckKey = stuckVirtualKey };
                    break;
                case "--idle":
                    if (!TryValue(args, ref i, out string idle) || !int.TryParse(idle, out int idleSeconds) || idleSeconds <= 0)
                        return options with { Error = "--idle 需要正整数（秒）" };
                    options = options with { IdleSeconds = idleSeconds };
                    break;
                default:
                    return options with { Error = "无法识别的参数：" + args[i] };
            }
        }

        return options;
    }

    private static bool TryValue(string[] args, ref int index, out string value)
    {
        if (index + 1 >= args.Length)
        {
            value = "";
            return false;
        }

        value = args[++index];
        return true;
    }
}
