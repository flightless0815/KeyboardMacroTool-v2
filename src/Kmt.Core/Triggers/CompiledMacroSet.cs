using Kmt.Core.Keys;
using Kmt.Core.Model;

namespace Kmt.Core.Triggers;

/// <summary>
/// 预编译的宏集合：把"这次按键有没有宏关心"变成一次数组下标查询，
/// 把"要检查哪些宏"变成一次预计算好的候选列表。回调因此不必遍历全部宏、
/// 不必解析热键文本、更不必分配内存 —— 这是旧实现最贵的一处开销。
/// 不可变：配置变更时整体重建并原子替换。
/// </summary>
public sealed class CompiledMacroSet
{
    public static readonly CompiledMacroSet Empty =
        new(Array.Empty<MacroDefinition>(), new bool[KeyCatalog.MaxVirtualKey + 1],
            new int[KeyCatalog.MaxVirtualKey + 1][], Array.Empty<int[]>(), Array.Empty<SequenceWindow[]>());

    private readonly bool[] _interesting;
    private readonly int[][] _candidates;

    /// <summary>
    /// 每个宏的"**更长候选**"：谁把它的触发条件当成前缀/子集。
    ///
    /// 为什么需要它（实测缺陷）：`MC = …+m+c` 与 `comic = …+m+c+o+m+i+c`，后者以前者为前缀。
    /// 原来步骤一凑齐就触发，于是按到第 6 个键短的那条抢跑，长的永远没机会。
    /// 编译期把这份关系算好，判定时才能问一句"还有更长的可能吗"，并把判定推到修饰键放开时。
    ///
    /// 顺序宏现在改用"**整段出现**"的窗口关系（见 <see cref="SequenceWindowsFor"/>）：
    /// 只认前缀的话，`comic = …+j+m+c+o+m+i+c` 与 `MC = …+m+c` 就识别不出重叠（实测双触发）。
    /// 全按宏仍然用子集关系 —— 组合键没有顺序，"包含"就是键集合的包含。
    /// </summary>
    private readonly int[][] _extenders;

    /// <summary>
    /// 每条顺序宏的"**被整段包含**"关系：谁（更长的那条）把自己的步骤整段包含进去，以及包含在哪结束。
    ///
    /// 例：`MC = m+c` 记下 `comic=(下标, 3)`（comic 的步骤 `j|m,c|o,m,i,c` 里窗口在第 3 步结束），
    /// 判定时只要问一句"comic 的进度到 3 了吗、还活着吗"，就知道该不该让位 —— 不必在热路径上比数组。
    /// </summary>
    private readonly SequenceWindow[][] _windows;

    /// <summary>一条更长的顺序宏把短宏整段包含进去的位置：<paramref name="EndOffset"/> 是窗口结束的步数。</summary>
    public readonly record struct SequenceWindow(int Index, int EndOffset);

    public IReadOnlyList<MacroDefinition> Macros { get; }

    public int Count => Macros.Count;

    private CompiledMacroSet(IReadOnlyList<MacroDefinition> macros, bool[] interesting, int[][] candidates,
        int[][] extenders, SequenceWindow[][] windows)
    {
        Macros = macros;
        _interesting = interesting;
        _candidates = candidates;
        _extenders = extenders;
        _windows = windows;
    }

    /// <summary>把 <paramref name="index"/> 当作前缀/子集的更长候选（绝不为 null）。全按宏用这份。</summary>
    public int[] ExtendersFor(int index) =>
        (uint)index < (uint)_extenders.Length ? _extenders[index] : Array.Empty<int>();

    /// <summary>把 <paramref name="index"/> 的步骤整段包含进去的更长的顺序宏（绝不为 null）。</summary>
    public SequenceWindow[] SequenceWindowsFor(int index) =>
        (uint)index < (uint)_windows.Length ? _windows[index] : Array.Empty<SequenceWindow>();

    public bool IsInteresting(int virtualKey) =>
        (uint)virtualKey <= KeyCatalog.MaxVirtualKey && _interesting[virtualKey];

    /// <summary>可能与该按键有关联的宏下标（可能为空数组，绝不为 null）。
    ///
    /// **同一个宏最多出现一次**：顺序触发允许同一个键出现多次（例如 <c>copilot+p+n+p</c>），
    /// 那时同一个键会为此宏登记多次 —— 不去重的后果是"一次按下被当成两步"，
    /// 于是 <c>p+p</c> 按一下 p 就触发了（真缺陷，已由用例钉住）。</summary>
    public int[] CandidatesFor(int virtualKey) =>
        (uint)virtualKey <= KeyCatalog.MaxVirtualKey ? _candidates[virtualKey] : Array.Empty<int>();

    /// <summary>
    /// 构建宏集合。无法编译的宏会被跳过并写入 <paramref name="warnings"/>，
    /// 单个坏配置不会让整个引擎失效。
    /// </summary>
    public static CompiledMacroSet Build(IReadOnlyList<MacroDefinition> macros, List<string>? warnings = null)
    {
        var interesting = new bool[KeyCatalog.MaxVirtualKey + 1];
        var buckets = new HashSet<int>[KeyCatalog.MaxVirtualKey + 1];
        var usable = new List<MacroDefinition>(macros.Count);
        var indexMap = new Dictionary<int, int>();

        for (int i = 0; i < macros.Count; i++)
        {
            var macro = macros[i];
            var trigger = macro.Trigger;

            if (trigger is null || !trigger.IsUsable)
            {
                warnings?.Add($"宏「{macro.Name}」的热键「{macro.TriggerText}」无法编译，已跳过");
                continue;
            }

            int index = usable.Count;
            usable.Add(macro);
            indexMap[i] = index;

            foreach (int required in trigger.AllKeys)
            {
                foreach (int actual in ExpandMatches(required))
                {
                    if ((uint)actual > KeyCatalog.MaxVirtualKey) continue;
                    interesting[actual] = true;
                    (buckets[actual] ??= new HashSet<int>()).Add(index);
                }
            }
        }

        var candidates = new int[KeyCatalog.MaxVirtualKey + 1][];
        for (int vk = 0; vk <= KeyCatalog.MaxVirtualKey; vk++)
        {
            candidates[vk] = buckets[vk] is { Count: > 0 } set ? set.ToArray() : Array.Empty<int>();
        }

        return new CompiledMacroSet(usable, interesting, candidates, BuildExtenders(usable), BuildSequenceWindows(usable));
    }

    /// <summary>
    /// 算出"步骤整段出现在更长的那条里"的关系（O(n²·L²)，只在配置加载/切换时跑一次）。
    ///
    /// 为什么不是前缀就够：使用者真实的那一对是 `comic = shift+win+copilot+j+m+c+o+m+i+c` 与
    /// `MC = shift+win+copilot+m+c` —— `m,c` 出现在 comic 的**中间**。只认前缀时引擎认为两者无关，
    /// 于是敲到第 3 个键 MC 就抢跑触发，敲完 comic 又触发一次（实测双触发）。
    /// </summary>
    private static SequenceWindow[][] BuildSequenceWindows(List<MacroDefinition> usable)
    {
        var windows = new SequenceWindow[usable.Count][];

        for (int i = 0; i < usable.Count; i++)
        {
            var shorter = usable[i].Trigger;
            if (shorter is null || !shorter.IsUsable || shorter.Mode != TriggerMode.Sequence || shorter.Steps.Length == 0)
            {
                windows[i] = Array.Empty<SequenceWindow>();
                continue;
            }

            List<SequenceWindow>? list = null;

            for (int j = 0; j < usable.Count; j++)
            {
                if (i == j) continue;

                var longer = usable[j].Trigger;
                if (longer is null || !longer.IsUsable || longer.Mode != TriggerMode.Sequence) continue;
                if (longer.Steps.Length <= shorter.Steps.Length) continue;

                // 每个"窗口结束位置"都记一条：短的凑齐时长的可能才走到第 3 步，也可能已经走到第 5 步。
                for (int end = shorter.Steps.Length; end <= longer.Steps.Length; end++)
                {
                    if (!WindowMatches(longer.Steps, end, shorter.Steps)) continue;
                    (list ??= new List<SequenceWindow>()).Add(new SequenceWindow(j, end));
                }
            }

            windows[i] = list is null ? Array.Empty<SequenceWindow>() : list.ToArray();
        }

        return windows;
    }

    /// <summary><paramref name="shorter"/> 是否整段等于 <paramref name="longer"/> 在 <paramref name="endOffset"/> 结束的那一段。</summary>
    private static bool WindowMatches(int[] longer, int endOffset, int[] shorter)
    {
        int start = endOffset - shorter.Length;
        if (start < 0) return false;

        for (int k = 0; k < shorter.Length; k++)
        {
            if (!SameKey(shorter[k], longer[start + k])) return false;
        }

        return true;
    }

    /// <summary>
    /// 算出"更长候选"关系（O(n²·L)，只在配置加载/切换时跑一次）。
    ///
    /// 两种形态都算：
    ///  · 顺序宏：步骤序列 A 是 B 的**前缀**且更短（`m+c` 之于 `m+c+o+m+i+c`）；
    ///  · 全按宏：必需键集合 A 是 B 的**子集**且更小（`ctrl+alt` 之于 `ctrl+alt+m`）。
    ///
    /// 比较用 <see cref="KeyCatalog.Matches"/> 双向判断，所以别名（Ctrl 与 LControl 之类）也算同一步。
    /// </summary>
    private static int[][] BuildExtenders(List<MacroDefinition> usable)
    {
        var extenders = new int[usable.Count][];

        for (int i = 0; i < usable.Count; i++)
        {
            var shorter = usable[i].Trigger;
            if (shorter is null || !shorter.IsUsable) { extenders[i] = Array.Empty<int>(); continue; }

            List<int>? list = null;

            for (int j = 0; j < usable.Count; j++)
            {
                if (i == j) continue;

                var longer = usable[j].Trigger;
                if (longer is null || !longer.IsUsable || longer.Mode != shorter.Mode) continue;

                bool extends = shorter.Mode == TriggerMode.Sequence
                    ? IsStepPrefix(shorter.Steps, longer.Steps)
                    : IsKeySubset(shorter.RequiredKeys, longer.RequiredKeys);

                if (extends) (list ??= new List<int>()).Add(j);
            }

            extenders[i] = list is null ? Array.Empty<int>() : list.ToArray();
        }

        return extenders;
    }

    private static bool IsStepPrefix(int[] shorter, int[] longer)
    {
        if (shorter.Length >= longer.Length) return false;

        for (int k = 0; k < shorter.Length; k++)
        {
            if (!SameKey(shorter[k], longer[k])) return false;
        }

        return true;
    }

    private static bool IsKeySubset(int[] shorter, int[] longer)
    {
        if (shorter.Length >= longer.Length) return false;

        foreach (int key in shorter)
        {
            bool found = false;
            foreach (int candidate in longer)
            {
                if (SameKey(key, candidate)) { found = true; break; }
            }

            if (!found) return false;
        }

        return true;
    }

    /// <summary>两个"必需键/步骤键"是不是同一个键（别名、左右键、Ctrl 与 LControl 都算同一个）。</summary>
    private static bool SameKey(int a, int b) =>
        a == b || KeyCatalog.Matches(a, b) || KeyCatalog.Matches(b, a);

    /// <summary>某个"必需键"实际可能以哪些键码上报。</summary>
    public static int[] ExpandMatches(int requiredKey) => requiredKey switch
    {
        // 0.2.1：候选位图必须与 KeyCatalog.Matches 口径一致 —— 否则"写 Lctrl、按右 Ctrl"
        // 连候选宏都不会被考虑（这一步发生在判定之前）。Ctrl / Alt 两侧互通，Shift 仍区分。
        KeyCatalog.VkControl or KeyCatalog.VkLControl or KeyCatalog.VkRControl =>
            new[] { KeyCatalog.VkControl, KeyCatalog.VkLControl, KeyCatalog.VkRControl },

        KeyCatalog.VkMenu or KeyCatalog.VkLMenu or KeyCatalog.VkRMenu =>
            new[] { KeyCatalog.VkMenu, KeyCatalog.VkLMenu, KeyCatalog.VkRMenu },

        KeyCatalog.VkShift => new[] { KeyCatalog.VkShift, KeyCatalog.VkLShift, KeyCatalog.VkRShift },
        KeyCatalog.VkLWin => new[] { KeyCatalog.VkLWin, KeyCatalog.VkRWin },
        KeyCatalog.VkRWin => new[] { KeyCatalog.VkLWin, KeyCatalog.VkRWin },
        _ => new[] { requiredKey },
    };
}
