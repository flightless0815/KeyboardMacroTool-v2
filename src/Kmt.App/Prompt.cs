using System.Windows.Forms;

namespace Kmt.App;

/// <summary>
/// 极简输入框（WinForms 没有内置的 InputBox，而为了一个输入框引 Microsoft.VisualBasic 不值得）。
///
/// 布局一律用 <see cref="TableLayoutPanel"/> + 按 DPI 缩放的尺寸：
/// 早先这里是手写的绝对坐标（Left/Top/Width/Height 全写死），在 200% 缩放下标题被切、
/// 输入框压住提示、按钮跑出窗体 —— 而它不在"只查主窗体"的自动布局检查范围里，所以漏了两轮。
/// 现在 <see cref="Create"/> 把构造与显示分开，布局检查可以直接构造它来查。
/// </summary>
internal static class Prompt
{
    public static string? Input(string title, string label, string initial)
    {
        using Form form = Create(title, label, initial, out TextBox input);

        return form.ShowDialog() == DialogResult.OK && input.Text.Trim().Length > 0
            ? input.Text.Trim()
            : null;
    }

    /// <summary>只构造不显示（供布局检查使用；<paramref name="input"/> 是那个文本框）。</summary>
    internal static Form Create(string title, string label, string initial, out TextBox input)
    {
        var form = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Font,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(14),
        };

        var text = new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 0, 6),
        };

        input = new TextBox
        {
            Text = initial,
            Width = Theme.Scale(form, 260),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 0, 12),
        };

        var ok = new Button
        {
            Text = "确定",
            DialogResult = DialogResult.OK,
            AutoSize = true,
            Margin = new Padding(8, 0, 0, 0),
        };

        var cancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            AutoSize = true,
        };

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);

        var grid = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 3,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            // 注意**不要 Dock**：Dock=Top/Fill 会让网格宽度跟随窗体，而窗体又要靠网格的首选尺寸撑大自己，
            // 结果是窗体缩到很小、内容全部溢出（实测弹窗只有 208px 宽，标签 374、输入框 640）。
            Location = new Point(0, 0),
            Margin = new Padding(0),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(text, 0, 0);
        grid.Controls.Add(input, 0, 1);
        grid.Controls.Add(buttons, 0, 2);

        form.Controls.Add(grid);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        form.ActiveControl = input;
        Theme.ApplyFont(form);

        return form;
    }
}
