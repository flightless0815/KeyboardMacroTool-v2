namespace Kmt.Core.Input;

/// <summary>
/// **按住登记表**：记录"哪些宏正处在按住状态"（触发键被按住，动作还在等收尾回调）。
///
/// 用途是"按住穿透"这类动作（例如改键 <c>Ralt</c> → <c>Rctrl</c>）：触发命中时登记一条，
/// 触发键**任意一个**抬起时结束这条记录，宿主据此让插件把按住的目标键放开。
///
/// 为什么单独一个类、而不是塞进 EngineHost：
///  · 这是**输入语义**（按下/抬起配对），属于核心逻辑，应当是纯的、可单测的 —— 真机按键的
///    自动化代价极高，把配对规则关在钩子线程里就等于没有回归测试；
///  · 它会被**钩子线程**调用，所以容量预先分配、不做任何分配、O(按住条数) 的线性扫描
///    （同时按住的宏数是个位数）。
///
/// 触发键集合取"这条宏编译后的全部触发键"（<see cref="Triggers.TriggerSpec.AllKeys"/>）：
/// 组合键少按一个键就不再是那个组合了 —— 先松开哪个都算结束，这才是"按住"的直觉。
/// </summary>
public sealed class TriggerHoldRegistry
{
    private readonly int[] _macroIndex;
    private readonly int[][] _triggerKeys;
    private readonly bool[] _swallowUps;
    private int _count;

    public TriggerHoldRegistry(int capacity)
    {
        capacity = Math.Max(1, capacity);
        _macroIndex = new int[capacity];
        _triggerKeys = new int[capacity][];
        _swallowUps = new bool[capacity];
    }

    /// <summary>同时处于按住状态的记录数。</summary>
    public int Count => _count;

    /// <summary>这条宏现在是否正被按住。</summary>
    public bool IsHeld(int macroIndex)
    {
        for (int i = 0; i < _count; i++)
        {
            if (_macroIndex[i] == macroIndex) return true;
        }

        return false;
    }

    /// <summary>
    /// 登记一条按住记录。已经在按住时返回 false —— 这正是"按住不放时系统重复发按下"要的结果：
    /// 重复的按下不该再执行一次动作（也不该重复登记）。
    ///
    /// <paramref name="swallowUps"/> 表示这次触发键的**按下**被吞掉了；抬起要不要一起吞必须与它一致：
    /// 只吞按下不吞抬起的话，系统会收到一个"没有按下过的抬起"；反过来则会留下一个"抬不起来的键"。
    /// </summary>
    public bool TryBegin(int macroIndex, int[] triggerKeys, bool swallowUps)
    {
        if (IsHeld(macroIndex)) return false;
        if (_count >= _macroIndex.Length) return false;

        _macroIndex[_count] = macroIndex;
        _triggerKeys[_count] = triggerKeys;
        _swallowUps[_count] = swallowUps;
        _count++;
        return true;
    }

    /// <summary>
    /// 某个键抬起：若它属于某条按住记录的触发键，就结束那条记录。
    /// 返回 false 表示这个抬起与任何按住记录无关（调用方照原样放行）。
    /// </summary>
    public bool TryEnd(int releasedKey, out int macroIndex, out bool swallowUp)
    {
        for (int i = 0; i < _count; i++)
        {
            if (!Contains(_triggerKeys[i], releasedKey)) continue;

            macroIndex = _macroIndex[i];
            swallowUp = _swallowUps[i];
            RemoveAt(i);
            return true;
        }

        macroIndex = -1;
        swallowUp = false;
        return false;
    }

    /// <summary>
    /// 全部结束，把还按住的宏下标写进 <paramref name="into"/> 并返回条数。
    /// 给"配置重载 / 引擎停止 / 钩子失效"的兜底用：**绝不能把按键留在按下状态**。
    /// </summary>
    public int Drain(int[] into)
    {
        int count = _count < into.Length ? _count : into.Length;
        for (int i = 0; i < count; i++) into[i] = _macroIndex[i];

        _count = 0;
        return count;
    }

    /// <summary>丢弃全部记录（不产生收尾动作；只有"本来就没有按键被按住"的场合才该用）。</summary>
    public void Clear() => _count = 0;

    /// <summary>用"最后一个顶上"的方式删除，避免搬动（顺序对按住记录没有意义）。</summary>
    private void RemoveAt(int index)
    {
        int last = _count - 1;
        _macroIndex[index] = _macroIndex[last];
        _triggerKeys[index] = _triggerKeys[last];
        _swallowUps[index] = _swallowUps[last];
        _triggerKeys[last] = null!;
        _count = last;
    }

    private static bool Contains(int[] keys, int key)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (keys[i] == key) return true;
        }

        return false;
    }
}
