using Kmt.Core.Keys;

namespace Kmt.Core.Triggers;

public enum TriggerMode
{
    /// <summary>全按触发：配置中的按键必须同时处于按下状态。</summary>
    All,

    /// <summary>顺序触发：修饰键保持按下，其余按键按配置顺序依次按下。</summary>
    Sequence,
}

/// <summary>
/// 编译好的触发条件。不可变：配置变更时整体重建并原子替换，钩子线程只读。
/// </summary>
public sealed class TriggerSpec
{
    public TriggerMode Mode { get; }

    /// <summary>原始热键文本（用于界面回显与日志）。</summary>
    public string Source { get; }

    /// <summary>全按模式：必需的键（去重后）。</summary>
    public int[] RequiredKeys { get; }

    /// <summary>顺序模式：必须保持按下的修饰键。</summary>
    public int[] HeldKeys { get; }

    /// <summary>顺序模式：按顺序触发的普通键（允许重复）。</summary>
    public int[] Steps { get; }

    /// <summary>非完全匹配：只要按下的键包含必需键即可触发。</summary>
    public bool PartialMatch { get; }

    /// <summary>触发后是否吞掉原按键（不让前台程序收到）。</summary>
    public bool SwallowTriggerKey { get; }

    /// <summary>顺序触发的进度超时（毫秒）。旧实现里这个值是死常量，从未生效。</summary>
    public int SequenceTimeoutMs { get; }

    /// <summary>该触发条件涉及的全部键（用于构建"兴趣位图"与候选索引）。</summary>
    public int[] AllKeys { get; }

    /// <summary>顺序模式下是否有可触发的步骤键；全按模式下是否有必需键。</summary>
    public bool IsUsable => Mode == TriggerMode.All ? RequiredKeys.Length > 0 : Steps.Length > 0;

    private TriggerSpec(
        TriggerMode mode,
        string source,
        int[] requiredKeys,
        int[] heldKeys,
        int[] steps,
        bool partialMatch,
        bool swallowTriggerKey,
        int sequenceTimeoutMs)
    {
        Mode = mode;
        Source = source;
        RequiredKeys = requiredKeys;
        HeldKeys = heldKeys;
        Steps = steps;
        PartialMatch = partialMatch;
        SwallowTriggerKey = swallowTriggerKey;
        SequenceTimeoutMs = sequenceTimeoutMs;

        var all = new List<int>(requiredKeys.Length + heldKeys.Length + steps.Length);
        all.AddRange(requiredKeys);
        all.AddRange(heldKeys);
        all.AddRange(steps);
        AllKeys = all.Distinct().ToArray();
    }

    public static TriggerSpec CreateAll(
        string source,
        IReadOnlyList<int> requiredKeys,
        bool partialMatch,
        bool swallowTriggerKey) =>
        new(TriggerMode.All,
            source,
            requiredKeys.Distinct().ToArray(),
            Array.Empty<int>(),
            Array.Empty<int>(),
            partialMatch,
            swallowTriggerKey,
            sequenceTimeoutMs: 0);

    /// <summary>
    /// 顺序触发。**非完全匹配对顺序宏同样有意义**（这一点以前是错的：这里曾经硬编码
    /// <c>partialMatch: false</c>，于是界面上那个开关对顺序宏完全不起作用）：
    ///  · 严格（false）：从保持键按下起，按到任何不是"当前期待步骤"的普通键 → 这条宏本次作废；
    ///  · 宽松（true）：外来按键忽略不计，步骤键按序推进，凑齐即触发。
    /// </summary>
    public static TriggerSpec CreateSequence(
        string source,
        IReadOnlyList<int> heldKeys,
        IReadOnlyList<int> steps,
        bool partialMatch,
        bool swallowTriggerKey,
        int sequenceTimeoutMs)
    {
        if (sequenceTimeoutMs <= 0) sequenceTimeoutMs = DefaultSequenceTimeoutMs;
        return new TriggerSpec(
            TriggerMode.Sequence,
            source,
            Array.Empty<int>(),
            heldKeys.Distinct().ToArray(),
            steps.ToArray(),
            partialMatch,
            swallowTriggerKey,
            sequenceTimeoutMs);
    }

    /// <summary>顺序触发默认超时：旧代码里的 <c>SeqTimeout = 3000</c> 从未被使用，这里让它真正生效。</summary>
    public const int DefaultSequenceTimeoutMs = 3000;

    /// <summary>把一个已解析的键集合格式化成规范文本。</summary>
    public static string FormatKeys(IEnumerable<int> keys)
    {
        var mods = new List<string>();
        var norms = new List<string>();
        var seen = new HashSet<int>();

        foreach (int key in keys)
        {
            int normalized = KeyCatalog.Normalize(key);
            if (!seen.Add(normalized)) continue;
            if (KeyCatalog.IsModifier(normalized)) mods.Add(KeyCatalog.Format(normalized));
            else norms.Add(KeyCatalog.Format(normalized));
        }

        mods.Sort(StringComparer.Ordinal);
        return string.Join("+", mods.Concat(norms));
    }
}
