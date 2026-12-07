using System.Drawing;
using System.Globalization;

namespace Kmt.Plugins.WindowTopmost;

/// <summary>
/// 边框颜色的解析与默认值（动作字段 <c>topmostColor</c>）。
///
/// 默认值必须与配置迁移写进去的一致：<c>src/Kmt.Core/Config/ConfigMigration.cs</c> 的
/// <c>case ActionToggleTopmost</c> 写的就是 <c>#00ff66</c>。两边不一致的症状很隐蔽 ——
/// 界面显示一个颜色、插件画另一个颜色（配置里本来就是那个值）。
/// </summary>
internal static class TopmostColor
{
    /// <summary>默认高亮色（与迁移写入的默认值一致）。</summary>
    internal const string Default = "#00ff66";

    /// <summary>
    /// 容错解析：<c>#rrggbb</c> / <c>rrggbb</c> / <c>#rgb</c> 都认（大小写不限）；
    /// 解析不出来返回 false，由调用方退回默认色。
    /// </summary>
    internal static bool TryParse(string? text, out Color color)
    {
        color = Color.Empty;

        string value = (text ?? "").Trim();
        if (value.StartsWith('#')) value = value[1..];

        // #abc 这种三位写法展开成 #aabbcc（人手抄颜色时很常见）
        if (value.Length == 3)
        {
            value = $"{value[0]}{value[0]}{value[1]}{value[1]}{value[2]}{value[2]}";
        }

        if (value.Length != 6) return false;
        if (!int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb)) return false;

        color = Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        return true;
    }

    /// <summary>
    /// 最终要画的颜色。**写坏了不报错、也不拦住置顶这个主功能** —— 退回默认色即可：
    /// 一个颜色值打错，不该让"置顶"这件用户真正想做的事失败。
    /// </summary>
    internal static Color Resolve(string? text) =>
        TryParse(text, out Color parsed)
            ? parsed
            : TryParse(Default, out Color fallback) ? fallback : Color.Lime;
}
