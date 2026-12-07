using Kmt.Core.Keys;

namespace Kmt.Core.Triggers;

/// <summary>
/// 按键 → 热键文本（<see cref="HotkeyParser"/> 的逆方向）。
///
/// 用途：录制把用户刚按下的键变成配置里的那段文本。放在 Core 而不是界面里，
/// 是因为"修饰键在前、普通键按按下顺序、通用修饰键优先"这条规则必须与解析器对得上，
/// 而这种"写出来的东西读不回来"的错误在界面里最难发现。
/// </summary>
public static class HotkeyText
{
    public static string Compose(IEnumerable<int> virtualKeys)
    {
        var arranged = ArrangeKeys(virtualKeys);
        return arranged.Count == 0 ? "" : string.Join("+", arranged.Select(Describe));
    }

    /// <summary>
    /// 规范化后的键序列：**修饰键在前**（按 ctrl → alt → shift → win 排序、同一个修饰键只算一次），
    /// **普通键保持按下顺序且保留重复**。
    ///
    /// 为什么不给"重复键"做去重：顺序触发里 <c>copilot+p+n+p</c> 的两次 <c>p</c> 是两个不同的步骤，
    /// 去重之后就再也触发不了了；而全按触发本来就在解析时把重复折叠成一组键（"一组键同时按下"），
    /// 所以保留重复对两种模式都安全 —— 录制因此**不需要**知道触发了什么模式，录到什么就是什么。
    /// </summary>
    public static List<int> ArrangeKeys(IEnumerable<int> virtualKeys)
    {
        var pressed = new List<int>();
        foreach (int key in virtualKeys)
        {
            if (key <= 0 || key > KeyCatalog.MaxVirtualKey) continue;
            pressed.Add(NormalizeModifier(key));
        }

        if (pressed.Count == 0) return pressed;

        var modifiers = new List<int>();
        var main = new List<int>();

        foreach (int key in pressed)
        {
            if (KeyCatalog.IsModifier(key)) modifiers.Add(key);
            else main.Add(key);
        }

        modifiers = modifiers.Distinct().OrderBy(ModifierRank).ToList();

        var arranged = new List<int>(modifiers.Count + main.Count);
        arranged.AddRange(modifiers);
        arranged.AddRange(main);
        return arranged;
    }

    /// <summary>把左右区分的修饰键折叠为通用修饰键（其余键原样返回）。</summary>
    private static int NormalizeModifier(int virtualKey) => virtualKey switch
    {
        KeyCatalog.VkLControl or KeyCatalog.VkRControl => KeyCatalog.VkControl,
        KeyCatalog.VkLShift or KeyCatalog.VkRShift => KeyCatalog.VkShift,
        KeyCatalog.VkLMenu or KeyCatalog.VkRMenu => KeyCatalog.VkMenu,
        _ => virtualKey,
    };

    private static int ModifierRank(int key) => key switch
    {
        KeyCatalog.VkControl => 0,
        KeyCatalog.VkLControl or KeyCatalog.VkRControl => 1,
        KeyCatalog.VkMenu => 2,
        KeyCatalog.VkLMenu or KeyCatalog.VkRMenu => 3,
        KeyCatalog.VkShift => 4,
        KeyCatalog.VkLShift or KeyCatalog.VkRShift => 5,
        KeyCatalog.VkLWin or KeyCatalog.VkRWin => 6,
        _ => 7,
    };

    private static string Describe(int virtualKey) => KeyCatalog.Format(virtualKey);

    /// <summary>是否只按了修饰键（这种"热键"没有可触发的普通键，不能保存）。</summary>
    public static bool IsModifiersOnly(IEnumerable<int> virtualKeys)
    {
        bool any = false;
        foreach (int key in virtualKeys)
        {
            if (key <= 0 || key > KeyCatalog.MaxVirtualKey) continue;
            any = true;
            if (!KeyCatalog.IsModifier(key)) return false;
        }

        return any;
    }
}
