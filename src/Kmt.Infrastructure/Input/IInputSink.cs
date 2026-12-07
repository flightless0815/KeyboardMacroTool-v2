namespace Kmt.Infrastructure.Input;

/// <summary>
/// 输入注入接缝（0.2.0 层 0 抽出）。
///
/// 为什么需要它：回放（leader 扣住的键还给系统）与动作注入原本直接调静态
/// <see cref="InputInjector"/>，而 "SendInput 只发出了一部分事件就抛异常" 这种失败
/// 只有 UIPI / 安全桌面等真机场景才会出现 —— 没有接缝就无法给 S7（回放失败不能卡键）写测试。
///
/// 生产实现见 <see cref="SendInputSink"/>，逐字转发到 <see cref="InputInjector"/>。
/// </summary>
public interface IInputSink
{
    void KeyDown(int virtualKey);

    void KeyUp(int virtualKey);

    /// <summary>按下并松开一个键。</summary>
    void Tap(int virtualKey, int holdMs = 20);

    /// <summary>同时按下多个键再一起松开（模拟组合键）。</summary>
    void Chord(IReadOnlyList<int> virtualKeys, int holdMs = 20);

    /// <summary>依次按下多个键（模拟顺序触发）。</summary>
    void Sequence(IReadOnlyList<int> virtualKeys, int gapMs = 30);

    /// <summary>按住保持键，依次敲击步骤键，再逆序松开保持键。</summary>
    void HoldAndType(IReadOnlyList<int> heldKeys, IReadOnlyList<int> stepKeys, int holdMs = 15, int gapMs = 30);

    /// <summary>以 Unicode 方式输入文本（不占用剪贴板）。</summary>
    void TypeText(string text);
}

/// <summary>生产用注入器：0.1.5 的 <see cref="InputInjector"/> 原样转发，语义不变。</summary>
public sealed class SendInputSink : IInputSink
{
    public static readonly SendInputSink Instance = new();

    public void KeyDown(int virtualKey) => InputInjector.KeyDown(virtualKey);

    public void KeyUp(int virtualKey) => InputInjector.KeyUp(virtualKey);

    public void Tap(int virtualKey, int holdMs = 20) => InputInjector.Tap(virtualKey, holdMs);

    public void Chord(IReadOnlyList<int> virtualKeys, int holdMs = 20) => InputInjector.Chord(virtualKeys, holdMs);

    public void Sequence(IReadOnlyList<int> virtualKeys, int gapMs = 30) => InputInjector.Sequence(virtualKeys, gapMs);

    public void HoldAndType(IReadOnlyList<int> heldKeys, IReadOnlyList<int> stepKeys, int holdMs = 15, int gapMs = 30)
        => InputInjector.HoldAndType(heldKeys, stepKeys, holdMs, gapMs);

    public void TypeText(string text) => InputInjector.TypeText(text);
}
