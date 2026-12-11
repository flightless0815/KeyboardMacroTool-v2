using System.Drawing;
using System.Windows.Forms;

namespace Kmt.App;

/// <summary>
/// 外观常量集中处。
///
/// 决策（M2b 边界）：沿用**系统默认控件外观**，不做自定义皮肤；但字号、间距、状态色必须集中，
/// 否则"每个面板各写一套 Padding"最后会变成对齐全靠手调。这里只放常量，不放控件工厂 ——
/// 界面代码仍然一眼能看出哪个控件放在哪。
/// </summary>
internal static class Theme
{
    public static readonly Font BaseFont = new("Microsoft YaHei UI", 9F);
    public static readonly Font TitleFont = new("Microsoft YaHei UI", 9F, FontStyle.Bold);
    public static readonly Font MonoFont = new("Consolas", 9F);

    public static readonly Padding WindowPadding = new(8);
    public static readonly Padding PanePadding = new(8);
    public static readonly Padding RowGap = new(0, 4, 0, 4);
    public static readonly Padding InlineGap = new(0, 0, 6, 0);

    public static readonly Color Ok = Color.FromArgb(0, 110, 60);
    public static readonly Color Warning = Color.FromArgb(170, 95, 0);
    public static readonly Color Error = Color.FromArgb(175, 0, 0);
    public static readonly Color Muted = Color.FromArgb(105, 105, 105);
    public static readonly Color Dirty = Color.FromArgb(0, 90, 160);

    public const int SidebarWidth = 250;
    public const int EditorWidth = 400;

    /// <summary>
    /// 底部状态区（状态行 + 最近事件 + 高级/诊断）的高度。0.2.1 从 220 提到 300：
    /// 高级/诊断里现在有九行（日志两项、占用提示、追踪两项、轮询、三个开关、自启动提示、清理按钮），
    /// 220 经 DPI 缩放后只剩约 283px 可视，得滚一整屏才能看到「前台探测间隔」。
    /// </summary>
    public const int StatusHeight = 300;
    public const int EventRows = 20;
    public const int RowHeight = 24;

    /// <summary>
    /// 把"设计像素"换算成当前 DPI 下的像素。
    ///
    /// 必须这么做的原因：WinForms 会按 DPI 缩放控件（150% 时文本框高 38px），
    /// 而我给行高/面板高写的是固定数字（28px）—— 结果就是控件比行高、标签压在输入框上。
    /// 凡是"容器尺寸"必须按这里的口径算；控件自身的高度尽量交给内容（AutoSize）。
    /// </summary>
    public static int Scale(Control control, int pixels) =>
        (int)Math.Round(pixels * (control.DeviceDpi <= 0 ? 96 : control.DeviceDpi) / 96.0);

    public static Padding Scale(Control control, Padding padding) => new(
        Scale(control, padding.Left),
        Scale(control, padding.Top),
        Scale(control, padding.Right),
        Scale(control, padding.Bottom));

    /// <summary>所有面板统一套用同一个字体（子控件不会自动继承，必须显式走一遍）。</summary>
    public static void ApplyFont(Control root)
    {
        root.Font = BaseFont;
        foreach (Control child in root.Controls) ApplyFont(child);
    }
}
