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
            pressed.Add(key);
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

    // 0.2.1：录制**保留左右**。
    //
    // 0.1.x 的写法是"把左右区分的修饰键折叠成通用修饰键"（左 Ctrl 录成 ctrl、右 Alt 录成 alt），
    // 好处是录出来更泛用，坏处是使用者按下右 Ctrl 录好的宏，左边也会触发 —— 他要的是"按下哪一侧就
    // 只认哪一侧"。现在：
    //   · 录制 → 原样保留 L/R（`Rctrl+a`、`Lalt+shift+f1`）；
    //   · 想让它两侧都算，就把文本里的 `Rctrl` 手改成 `ctrl`（解析器认通用写法，匹配时两侧都成立）。
    // 反过来（"没有 L/R 标的设定为两种都能触发"）由 KeyCatalog.Matches 的通用修饰键分支保证。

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
