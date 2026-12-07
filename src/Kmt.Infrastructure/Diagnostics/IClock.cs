namespace Kmt.Infrastructure.Diagnostics;

/// <summary>
/// 时间源接缝（0.2.0 层 0 抽出）。
///
/// 为什么需要它：热路径（钩子回调、leader 回放、记账）里的时间戳全部来自
/// <see cref="MonotonicClock"/>，但那是**静态**的 —— 单测无法把一个"假时钟"塞进去，
/// 于是"回调某一段花了多久""回放事件排在哪一毫秒"这类断言只能靠真机观察。
///
/// 生产实现见 <see cref="MonotonicClockSource"/>（等价于原来的静态调用），
/// 测试实现是一个可手动推进的假时钟（见 tests\Kmt.Stability.Harness 的接缝用例）。
/// </summary>
public interface IClock
{
    /// <summary>单调毫秒（相对进程启动的某个原点，只用于差值）。</summary>
    long NowMs { get; }

    /// <summary>单调原始计数（精度更高，用于算微秒级耗时）。</summary>
    long RawTicks { get; }

    /// <summary>把原始计数换算成微秒。</summary>
    double TicksToMicroseconds(long ticks);
}

/// <summary>生产用时间源：逐字转发到 <see cref="MonotonicClock"/>，行为与 0.1.5 完全一致。</summary>
public sealed class MonotonicClockSource : IClock
{
    public static readonly MonotonicClockSource Instance = new();

    private MonotonicClockSource()
    {
    }

    public long NowMs => MonotonicClock.NowMs;

    public long RawTicks => MonotonicClock.RawTicks;

    public double TicksToMicroseconds(long ticks) => MonotonicClock.TicksToMicroseconds(ticks);
}
