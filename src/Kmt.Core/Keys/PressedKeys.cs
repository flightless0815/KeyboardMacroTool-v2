namespace Kmt.Core.Keys;

/// <summary>
/// 当前按下键集合（256 位位图）。只在钩子线程内使用，因此不加锁；
/// 全部操作都是常数时间且不分配内存 —— 这是"回调里不做重活"的基础设施之一。
/// </summary>
public sealed class PressedKeys
{
    private const int WordCount = KeyCatalog.MaxVirtualKey / 64 + 1; // 4
    private readonly ulong[] _bits = new ulong[WordCount];

    public int Count { get; private set; }

    /// <summary>置位；返回 true 表示该键此前未按下（即这是一次真实的按下，而非自动重复）。</summary>
    public bool Add(int virtualKey)
    {
        if ((uint)virtualKey > KeyCatalog.MaxVirtualKey) return false;
        int word = virtualKey >> 6;
        ulong mask = 1UL << (virtualKey & 63);
        if ((_bits[word] & mask) != 0) return false;
        _bits[word] |= mask;
        Count++;
        return true;
    }

    /// <summary>清位；返回 true 表示该键此前确实处于按下状态。</summary>
    public bool Remove(int virtualKey)
    {
        if ((uint)virtualKey > KeyCatalog.MaxVirtualKey) return false;
        int word = virtualKey >> 6;
        ulong mask = 1UL << (virtualKey & 63);
        if ((_bits[word] & mask) == 0) return false;
        _bits[word] &= ~mask;
        Count--;
        return true;
    }

    public bool Contains(int virtualKey) =>
        (uint)virtualKey <= KeyCatalog.MaxVirtualKey &&
        (_bits[virtualKey >> 6] & (1UL << (virtualKey & 63))) != 0;

    /// <summary>
    /// 按"必需键"语义判断是否按下：Ctrl / Alt 的左右两侧互通（含带标记的写法），
    /// Shift 仅通用写法互通 —— 与 <see cref="KeyCatalog.Matches"/> 是同一套口径。
    /// </summary>
    public bool ContainsMatching(int requiredKey)
    {
        if (Contains(requiredKey)) return true;

        return requiredKey switch
        {
            KeyCatalog.VkControl or KeyCatalog.VkLControl or KeyCatalog.VkRControl =>
                Contains(KeyCatalog.VkControl) || Contains(KeyCatalog.VkLControl) || Contains(KeyCatalog.VkRControl),

            KeyCatalog.VkMenu or KeyCatalog.VkLMenu or KeyCatalog.VkRMenu =>
                Contains(KeyCatalog.VkMenu) || Contains(KeyCatalog.VkLMenu) || Contains(KeyCatalog.VkRMenu),

            KeyCatalog.VkShift => Contains(KeyCatalog.VkLShift) || Contains(KeyCatalog.VkRShift),

            KeyCatalog.VkLWin => Contains(KeyCatalog.VkRWin),
            KeyCatalog.VkRWin => Contains(KeyCatalog.VkLWin),
            _ => false,
        };
    }

    /// <summary>
    /// 是否与必需键集合完全一致（严格全按触发）。
    /// 判定的是"语义相等"：例如必需 {ctrl, a} 与实际按下 {Lctrl, a} 视为相等。
    /// </summary>
    public bool SetEqualsSemantic(ReadOnlySpan<int> requiredKeys)
    {
        if (requiredKeys.Length != Count) return false;
        foreach (int required in requiredKeys)
        {
            if (!ContainsMatching(required)) return false;
        }
        return true;
    }

    /// <summary>是否包含全部必需键（非完全匹配）。</summary>
    public bool ContainsAll(ReadOnlySpan<int> requiredKeys)
    {
        foreach (int required in requiredKeys)
        {
            if (!ContainsMatching(required)) return false;
        }
        return true;
    }

    /// <summary>
    /// 按下集合是否**全部**落在给定的这组键里（"这串按键还在某个序列宏的保持键组合内"）。
    /// 用于 leader 抢占：用户多按了别的键，就说明他不是在走这个宏，不该抢。
    /// </summary>
    public bool AllWithin(ReadOnlySpan<int> allowedKeys)
    {
        if (Count == 0) return true;

        for (int word = 0; word < WordCount; word++)
        {
            ulong bits = _bits[word];
            while (bits != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                int virtualKey = (word << 6) + bit;

                bool allowed = false;
                foreach (int key in allowedKeys)
                {
                    if (KeyCatalog.Matches(key, virtualKey)) { allowed = true; break; }
                }

                if (!allowed) return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 按下集合的快照（升序）。只在延迟窗口打开/诊断这类**非热路径**上调用，允许分配。
    /// </summary>
    public int[] ToArray()
    {
        var keys = new List<int>(Count);
        for (int word = 0; word < WordCount; word++)
        {
            ulong bits = _bits[word];
            while (bits != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                keys.Add((word << 6) + bit);
            }
        }

        return keys.ToArray();
    }

    public void Clear()
    {
        Array.Clear(_bits, 0, _bits.Length);
        Count = 0;
    }

    /// <summary>
    /// 把本集合整体复制到另一个集合（覆盖目标）。常数时间、不分配 —— 用于 S6 的"影子集合"：
    /// 清空按下集合之前先照一张相，这样之后到达的抬起事件仍能被认出来。
    /// </summary>
    public void CopyTo(PressedKeys target)
    {
        if (target is null || ReferenceEquals(target, this)) return;

        for (int word = 0; word < WordCount; word++) target._bits[word] = _bits[word];
        target.Count = Count;
    }

    /// <summary>把按下集合格式化为文本。仅用于诊断路径（会分配内存），不要在热路径调用。</summary>
    public string Format()
    {
        var keys = new List<string>(Count);
        for (int virtualKey = 0; virtualKey <= KeyCatalog.MaxVirtualKey; virtualKey++)
        {
            if (Contains(virtualKey)) keys.Add(KeyCatalog.Format(virtualKey));
        }
        return keys.Count == 0 ? "(空)" : string.Join("+", keys);
    }
}
