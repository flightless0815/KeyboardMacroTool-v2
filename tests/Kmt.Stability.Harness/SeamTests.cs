using System.Runtime.InteropServices;
using Kmt.Infrastructure.Diagnostics;
using Kmt.Infrastructure.Input;
using Kmt.Infrastructure.Interop;

namespace Kmt.Stability.Harness;

/// <summary>
/// 接缝自检（0.2.0 层 0 的接缝 + 层 1 的 A2 分段耗时）。
///
/// 这里用假时钟 / 假注入 / 假钩子驱动**真实的** <see cref="InputHost"/> 回调路径，
/// 证明三件事：
///   1. 钩子接缝能把合成事件送进真实回调（后续 S1/S2/S3 的用例都建立在这条路上）；
///   2. 分段时刻确实由输入层（入口/解码）与引擎侧（判定/入队/回放）分别填写，且耗时单调；
///   3. 回放注入走的是注入接缝，而不是直连 SendInput（S7 的前提）。
/// </summary>
internal static class SeamTests
{
    public static int Run(string configDir)
    {
        int failures = 0;

        string logDir = Path.Combine(configDir, "seams");
        using var log = new EngineLog(logDir, "seams", retainDays: 1, mirrorToConsole: false);
        var counters = new RuntimeCounters();
        var clock = new FakeClock();
        var sink = new RecordingSink();
        var hook = new FakeHotkeyHook();

        var options = new InputHostOptions
        {
            // 看门狗拉到 10 分钟：本用例只关心回调本身，不允许后台巡检插入重装。
            WatchdogIntervalMs = 600_000,
            HookSilenceThresholdMs = 600_000,
            // 阈值设 -1 → 每一次回调都算"慢回调"，于是分段一定能被观测到。
            SlowCallbackMicros = -1,
        };

        using var host = new InputHost(log, counters, options, clock, sink, hook);

        SlowCallbackInfo? captured = null;
        host.SlowCallback += info => captured = info;

        bool handlerCalled = false;
        host.KeyEventHandler = (int virtualKey, bool isDown, ref CallbackSegments segments) =>
        {
            handlerCalled = true;

            // 模拟引擎侧三段耗时：判定 40 µs、入队 10 µs、回放 600 µs（1 tick = 1 µs）。
            clock.Advance(40);
            segments.Judged = clock.RawTicks;
            clock.Advance(10);
            segments.Enqueued = clock.RawTicks;
            clock.Advance(600);
            segments.Replay = clock.RawTicks;

            return false;
        };

        if (!host.Start(TimeSpan.FromSeconds(5)))
        {
            Console.WriteLine("[FAIL] 输入宿主启动失败（假钩子安装应总是成功）");
            return 1;
        }

        Check(ref failures, hook.InstallCount >= 1, "假钩子应被安装一次");
        Check(ref failures, host.IsHookInstalled, "假钩子装好后 IsHookInstalled 应为 true");

        IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.KbdLlHookStruct>());
        try
        {
            var data = new NativeMethods.KbdLlHookStruct { VkCode = 0x41, ScanCode = 0x1E, Flags = 0 };
            Marshal.StructureToPtr(data, buffer, false);

            clock.Advance(25);   // 模拟"事件到达前已经过了 25 µs"
            hook.Callback?.Invoke(0, (IntPtr)NativeMethods.WmKeyDown, buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        Check(ref failures, handlerCalled, "假钩子应把合成事件送进真实的按键回调");

        if (captured is { } info)
        {
            CallbackSegments s = info.Segments;
            Check(ref failures, s.Entry != 0 && s.Mapped >= s.Entry, "分段：入口 → 解码 应被填写且单调");
            Check(ref failures, s.HasJudged && s.Judged >= s.Mapped, "分段：解码 → 判定 应由引擎侧填写");
            Check(ref failures, s.HasEnqueued && s.Enqueued >= s.Judged, "分段：判定 → 入队 应由引擎侧填写");
            Check(ref failures, s.HasReplay && s.Replay >= s.Enqueued, "分段：入队 → 回放 应由引擎侧填写");
            Check(ref failures, info.Micros > 0, $"整段耗时应大于 0（实测 {info.Micros:F1} 微秒）");
            Check(ref failures, info.ThresholdMicros == -1, "阈值应原样随事件带出");
            Check(ref failures, info.Gen0Collections >= 0 && info.Gen2Collections >= 0, "GC 次数应随事件带出");
        }
        else
        {
            Check(ref failures, false, "应当收到一次慢回调事件（阈值 -1 → 每次回调都算慢）");
        }

        // 回放必须走注入接缝，而不是直连 SendInput：否则 S7（注入失败不能卡键）无从测起。
        sink.Events.Clear();
        host.ReplayKeys(new[] { 0x41 }, new[] { 0x42 });
        Check(ref failures, sink.Events.Count == 2 && sink.Events[0] == "down:65" && sink.Events[1] == "up:66",
            $"回放应通过注入接缝（实测 [{string.Join(", ", sink.Events)}]）");

        Console.WriteLine(failures == 0 ? "SEAMS: PASS" : $"SEAMS: FAIL（{failures} 项）");
        return failures == 0 ? 0 : 1;
    }

    private static void Check(ref int failures, bool ok, string message)
    {
        Console.WriteLine((ok ? "[OK]   " : "[FAIL] ") + message);
        if (!ok) failures++;
    }

    /// <summary>假时钟：1 tick = 1 µs，可手动推进，用来断言分段耗时。</summary>
    private sealed class FakeClock : IClock
    {
        private long _ticks = 1_000_000;

        public long NowMs => _ticks / 1000;

        public long RawTicks => Volatile.Read(ref _ticks);

        public void Advance(long micros) => Interlocked.Add(ref _ticks, micros);

        public double TicksToMicroseconds(long ticks) => ticks;
    }

    /// <summary>假注入器：只记录顺序，不碰 SendInput。</summary>
    private sealed class RecordingSink : IInputSink
    {
        public List<string> Events { get; } = new();

        public void KeyDown(int virtualKey) => Events.Add("down:" + virtualKey);

        public void KeyUp(int virtualKey) => Events.Add("up:" + virtualKey);

        public void Tap(int virtualKey, int holdMs = 20) => Events.Add("tap:" + virtualKey);

        public void Chord(IReadOnlyList<int> virtualKeys, int holdMs = 20) => Events.Add("chord:" + virtualKeys.Count);

        public void Sequence(IReadOnlyList<int> virtualKeys, int gapMs = 30) => Events.Add("sequence:" + virtualKeys.Count);

        public void HoldAndType(IReadOnlyList<int> heldKeys, IReadOnlyList<int> stepKeys, int holdMs = 15, int gapMs = 30)
            => Events.Add("holdandtype:" + stepKeys.Count);

        public void TypeText(string text) => Events.Add("text:" + text.Length);
    }

    /// <summary>假钩子：保存回调供用例驱动，可指定安装失败的错误码。</summary>
    private sealed class FakeHotkeyHook : IHotkeyHook
    {
        public LowLevelHookCallback? Callback { get; private set; }

        public int InstallResult { get; set; }

        public int InstallCount { get; private set; }

        public bool IsInstalled { get; private set; }

        public string Description => "FAKE";

        public int Install(LowLevelHookCallback callback)
        {
            InstallCount++;
            Callback = callback;
            IsInstalled = InstallResult == 0;
            return InstallResult;
        }

        public void Uninstall() => IsInstalled = false;

        public IntPtr CallNext(int nCode, IntPtr wParam, IntPtr lParam) => IntPtr.Zero;
    }
}
