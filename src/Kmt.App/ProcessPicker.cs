using System.Diagnostics;
using System.Windows.Forms;

namespace Kmt.App;

/// <summary>
/// 「选择进程」对话框：列出当前正在运行的进程，可搜索、可按列排序，多选后加进应用套的匹配名单。
///
/// 三个刻意的决定：
///  · **数据来自界面进程自己枚举**（<see cref="Process.GetProcesses"/>），不新增 IPC 契约：
///    匹配名单是"前台的进程名"，界面本来就能看到；让引擎多一条"列出进程"的消息只会多一处要维护的契约。
///  · **默认只列有可见窗口的程序**：一屏里大半是后台服务，而使用者要匹配的几乎总是"他看得见的那个程序"。
///  · **构造与显示分开**（<see cref="Create"/>）：离屏布局检查能把对话框本身也查一遍 ——
///    早先"输入框弹窗在 200% 缩放下标题被切、按钮跑出窗体"就是因为对话框不在检查范围里而漏了两轮。
/// </summary>
internal static class ProcessPicker
{
    /// <summary>选中的进程名（已按引擎的规范化去重）；取消返回 null。</summary>
    public static IReadOnlyList<string>? Pick(IWin32Window owner)
    {
        using Form form = Create(out ListView list, out _, out _, out _, out _, out _, owner as Control);

        if (form.ShowDialog(owner) != DialogResult.OK) return null;

        var names = new List<string>();
        foreach (ListViewItem item in list.SelectedItems)
        {
            if (item.Tag is ProcessRow row && !names.Contains(row.Name, StringComparer.OrdinalIgnoreCase)) names.Add(row.Name);
        }

        // 只点了一下（没多选）也要能用：取当时高亮的那一行。
        if (names.Count == 0 && list.FocusedItem?.Tag is ProcessRow focused) names.Add(focused.Name);

        return names;
    }

    /// <summary>
    /// 只构造不显示（供布局检查与自测使用）。
    /// <paramref name="dpiSource"/> 是尺寸缩放的依据：给一个已经显示的控件（主窗体），
    /// 没给就按 96 DPI 算 —— 对话框自己此时还没有句柄，读不到真实 DPI。
    /// </summary>
    internal static Form Create(
        out ListView list,
        out TextBox search,
        out CheckBox allProcesses,
        out Button refresh,
        out Button ok,
        out Button cancel,
        Control? dpiSource = null)
    {
        var form = new Form
        {
            Text = "选择进程",
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Font,
        };

        int S(int pixels) => Theme.Scale(dpiSource ?? form, pixels);

        form.ClientSize = new Size(S(700), S(460));
        form.MinimumSize = new Size(S(460), S(320));
        form.Padding = new Padding(S(12));

        list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = true,
            HideSelection = false,
            UseCompatibleStateImageBehavior = false,
        };

        list.Columns.Add("进程名", S(220));
        list.Columns.Add("窗口标题", S(340));
        list.Columns.Add("PID", S(70));

        search = new TextBox { Dock = DockStyle.Fill };
        allProcesses = new CheckBox { Text = "显示全部进程（含没有窗口的）", AutoSize = true };
        refresh = new Button { Text = "刷新", AutoSize = true };
        ok = new Button { Text = "添加", AutoSize = true, DialogResult = DialogResult.OK };
        cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };

        var searchRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0),
        };
        searchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        searchRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        searchRow.Controls.Add(new Label { Text = "搜索", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        searchRow.Controls.Add(search, 1, 0);

        var optionsRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0),
        };
        optionsRow.Controls.Add(allProcesses);
        optionsRow.Controls.Add(refresh);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Margin = new Padding(0),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);

        var hint = new Label
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            ForeColor = Theme.Muted,
            Text = "可以多选（Ctrl / Shift）。加进去的是进程名，不用写目录与 .exe。",
        };

        // Dock 的叠加顺序与 Controls.Add 相反：这里按"从上到下"倒着加。
        form.Controls.Add(list);
        form.Controls.Add(hint);
        form.Controls.Add(buttons);
        form.Controls.Add(optionsRow);
        form.Controls.Add(searchRow);

        form.AcceptButton = ok;
        form.CancelButton = cancel;

        // ---------------- 数据与交互 ----------------
        // out 参数不能被 lambda / 本地函数捕获 —— 拷进局部变量，下面的交互逻辑一律用它们。
        ListView listView = list;
        TextBox searchBox = search;
        CheckBox allBox = allProcesses;
        Button refreshButton = refresh;

        bool showAll = false;
        int sortColumn = 0;
        bool sortAscending = true;
        var rows = new List<ProcessRow>();

        void Reload()
        {
            rows = Enumerate(showAll);
            ApplyFilter();
        }

        void ApplyFilter()
        {
            string needle = searchBox.Text.Trim();

            IEnumerable<ProcessRow> view = rows;
            if (needle.Length > 0)
            {
                view = view.Where(row =>
                    row.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    row.Title.Contains(needle, StringComparison.OrdinalIgnoreCase));
            }

            List<ProcessRow> ordered = view.ToList();
            ordered.Sort((a, b) => Compare(a, b, sortColumn, sortAscending));

            listView.BeginUpdate();
            try
            {
                listView.Items.Clear();
                foreach (ProcessRow row in ordered)
                {
                    var item = new ListViewItem(row.Name) { Tag = row, ToolTipText = row.Name };
                    item.SubItems.Add(row.Title.Length > 0 ? row.Title : "(无窗口)");
                    item.SubItems.Add(row.Pid.ToString());
                    listView.Items.Add(item);
                }

                // 排序指示画在列头上（不写进列表内容，免得复制出来带箭头）
                for (int i = 0; i < listView.Columns.Count; i++)
                {
                    string title = i switch { 0 => "进程名", 1 => "窗口标题", _ => "PID" };
                    if (i == sortColumn) title += sortAscending ? "  ▲" : "  ▼";
                    if (listView.Columns[i].Text != title) listView.Columns[i].Text = title;
                }
            }
            finally
            {
                listView.EndUpdate();
            }
        }

        searchBox.TextChanged += (_, _) => ApplyFilter();

        allBox.CheckedChanged += (_, _) =>
        {
            showAll = allBox.Checked;
            Reload();
        };

        refreshButton.Click += (_, _) =>
        {
            string keep = searchBox.Text;
            Reload();
            searchBox.Text = keep;
        };

        listView.ColumnClick += (_, e) =>
        {
            if (e.Column == sortColumn) sortAscending = !sortAscending;
            else
            {
                sortColumn = e.Column;
                sortAscending = true;
            }

            ApplyFilter();
        };

        Reload();
        return form;
    }

    /// <summary>
    /// 读窗口标题 —— **必须带超时**。
    ///
    /// <c>Process.MainWindowTitle</c> 内部是同步的 <c>GetWindowText</c>：目标窗口如果卡住（无响应），
    /// 这一行会一直等下去，而枚举是在界面线程上做的 → 整个对话框冻结（实测：布局检查因此间歇性超时）。
    /// 这里用 <c>SendMessageTimeout</c> + <c>SMTO_ABORTIFHUNG</c>，每个窗口最多等 100 毫秒。
    /// </summary>
    private static string WindowTitle(IntPtr window)
    {
        if (window == IntPtr.Zero) return "";

        try
        {
            if (SendMessageTimeout(window, WmGetTextLength, IntPtr.Zero, null, SmtoAbortIfHung, 100, out IntPtr length) == IntPtr.Zero)
            {
                return "";
            }

            int size = (int)length;
            if (size <= 0 || size > 4096) return "";

            var buffer = new System.Text.StringBuilder(size + 1);
            if (SendMessageTimeout(window, WmGetText, (IntPtr)buffer.Capacity, buffer, SmtoAbortIfHung, 100, out _) == IntPtr.Zero)
            {
                return "";
            }

            return buffer.ToString();
        }
        catch
        {
            return "";
        }
    }

    private const uint WmGetText = 0x000D;
    private const uint WmGetTextLength = 0x000E;
    private const uint SmtoAbortIfHung = 0x0002;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr window, uint message, IntPtr wParam, System.Text.StringBuilder? lParam, uint flags, uint timeout, out IntPtr result);

    /// <summary>
    /// 枚举进程。**每个进程都要单独 try/catch**：受保护或刚好退出的进程读属性会抛，
    /// 那种时刻不该让整个对话框失败（实测系统进程里就有）。
    /// </summary>
    private static List<ProcessRow> Enumerate(bool includeWindowless)
    {
        var rows = new List<ProcessRow>();

        foreach (Process process in Process.GetProcesses())
        {
            try
            {
                string name = process.ProcessName;
                if (IsOwnProcess(name)) continue;

                IntPtr handle = process.MainWindowHandle;
                if (!includeWindowless && handle == IntPtr.Zero) continue;

                // 标题只在"确实有窗口"时去读（读标题是要发消息的，能少读就少读）
                string title = handle == IntPtr.Zero ? "" : WindowTitle(handle);

                rows.Add(new ProcessRow(name, title, process.Id));
            }
            catch
            {
                // 读不到就跳过这个进程 —— 列表是给人挑的，不是审计工具
            }
            finally
            {
                process.Dispose();
            }
        }

        return rows;
    }

    /// <summary>本工具自己的进程不该出现在候选里（谁会想"切到 KMT 的时候生效"？）。</summary>
    private static bool IsOwnProcess(string processName) =>
        processName.Equals("Kmt.Engine", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("Kmt.App", StringComparison.OrdinalIgnoreCase);

    private static int Compare(ProcessRow a, ProcessRow b, int column, bool ascending) =>
        CompareRows(a.Name, a.Title, a.Pid, b.Name, b.Title, b.Pid, column, ascending);

    /// <summary>
    /// 列头排序的比较函数。
    ///
    /// 单独抽出来是为了**能被自测直接调用**：<c>ColumnClick</c> 由原生控件在用户点击时抛出，
    /// 从外部触发不了，所以"点列头能排序"这件事只能靠这个纯函数钉住。
    /// 同值时按进程名兜底，保证排序稳定（否则每次刷新顺序都可能变）。
    /// </summary>
    internal static int CompareRows(
        string nameA, string titleA, int pidA,
        string nameB, string titleB, int pidB,
        int column, bool ascending)
    {
        int result = column switch
        {
            1 => string.Compare(titleA, titleB, StringComparison.OrdinalIgnoreCase),
            2 => pidA.CompareTo(pidB),
            _ => string.Compare(nameA, nameB, StringComparison.OrdinalIgnoreCase),
        };

        if (result == 0) result = string.Compare(nameA, nameB, StringComparison.OrdinalIgnoreCase);
        return ascending ? result : -result;
    }

    private sealed record ProcessRow(string Name, string Title, int Pid);
}
