using System.Windows.Forms;
using Kmt.Core.Config;

namespace Kmt.App;

/// <summary>
/// 中栏：当前应用套的宏列表 —— 分组、搜索、启停。
///
/// 列表用 ListView（明细视图）而不是自绘列表：分组是**单层字符串**，用一列 + 一个分组过滤器
/// 就能表达清楚，而且用户能按列排序、能多选（整组启停与批量启用都落在多选上）。
/// </summary>
internal sealed class MacroListPane : UserControl
{
    private readonly ConfigDraft _draft;

    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        MultiSelect = true,
        HideSelection = false,
        CheckBoxes = true,
    };

    private readonly TextBox _search = new() { Width = 220 };
    private readonly CheckBox _currentOnly = new() { Text = "仅当前应用套", Checked = true, AutoSize = true };
    private readonly ComboBox _groupFilter = new() { Width = 140, DropDownStyle = ComboBoxStyle.DropDownList };

    private readonly Button _add = new() { Text = "新建", AutoSize = true };
    private readonly Button _duplicate = new() { Text = "复制", AutoSize = true };
    private readonly Button _remove = new() { Text = "删除", AutoSize = true };
    private readonly Button _enable = new() { Text = "启用", AutoSize = true };
    private readonly Button _disable = new() { Text = "停用", AutoSize = true };
    private readonly Button _groupOn = new() { Text = "整组启用", AutoSize = true };
    private readonly Button _groupOff = new() { Text = "整组停用", AutoSize = true };
    private readonly Button _setGroup = new() { Text = "设置分组…", AutoSize = true };
    // AutoSize：高度由文字决定。写死高度在高 DPI 下会把文字切掉半截（实测过）。
    private readonly Label _summary = new() { Dock = DockStyle.Bottom, AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 2, 0, 2) };

    private bool _binding;

    /// <summary>上次同步时列表所对应的应用套：它变了，列表内容才真的变了（其余情况只动选中态）。</summary>
    private string? _syncedAppSetId;

    /// <summary>
    /// 视图排序列（-1 = 不排序 = 落盘顺序）。**纯视图**：不落盘、不写配置、不记住 ——
    /// 每次打开界面都回到落盘顺序，免得使用者把"看到的样子"当成"配置里的样子"。
    /// </summary>
    private int _sortColumn = -1;

    private bool _sortAscending = true;

    /// <summary>拖动时的落点（插到第几行之前；-1 = 没在拖）。</summary>
    private int _dropIndex = -1;

    /// <summary>右键菜单（列表是唯一入口：底部按钮只能点，多选后要能按右键批量操作）。</summary>
    private readonly ContextMenuStrip _menu = new();

    /// <summary>这次右键是点在**行上**还是空白处（空白处只放行 新建/全选/反选）。</summary>
    private bool _menuOnRow;

    /// <summary>最近一次批量操作的反馈（显示在摘要行末尾）。</summary>
    private string? _lastAction;

    /// <summary>列头（与 <see cref="RowCells"/> 一一对应；`#` 是落盘序号，不是行号）。</summary>
    private static readonly string[] ColumnTitles = { "#", "", "名称", "热键", "触发", "动作", "分组", "非完全匹配" };

    /// <summary>
    /// 动作 id → 显示名。**内容来自引擎下发的动作目录**（界面不认识任何具体动作）。
    /// 目录里没有的 id 原样显示 —— 列表要如实告诉使用者"这条宏的动作现在没人认领"。
    /// </summary>
    private Kmt.Contracts.Actions.ActionCatalogSnapshot? _catalog;

    public MacroListPane(ConfigDraft draft)
    {
        _draft = draft;
        Dock = DockStyle.Fill;
        Padding = Theme.PanePadding;

        // 列：# 落盘序号（排序时它跟着行走，"真实顺序"永远看得见）、启用、名称、热键、触发、动作、分组、非完全匹配
        _list.Columns.Add("#", 40);
        _list.Columns.Add("", 28);
        _list.Columns.Add("名称", 190);
        _list.Columns.Add("热键", 120);
        _list.Columns.Add("触发", 70);
        _list.Columns.Add("动作", 90);
        _list.Columns.Add("分组", 90);
        _list.Columns.Add("非完全匹配", 80);

        // 点列头 = 视图排序（单列、稳定；同值按落盘顺序）。点 `#` 列回到落盘顺序。
        _list.ColumnClick += (_, e) => SortByColumn(e.Column);

        // 拖动重排：门槛见 CanReorder()。只改草稿，仍然 Ctrl+S 才落盘（与其它编辑一致）。
        _list.AllowDrop = true;
        _list.ItemDrag += (_, e) =>
        {
            if (!CanReorder() || e.Item is not ListViewItem dragged) return;
            _list.DoDragDrop(dragged, DragDropEffects.Move);
        };

        _list.DragOver += (_, e) =>
        {
            if (!CanReorder())
            {
                e.Effect = DragDropEffects.None;
                ClearDropLine();
                return;
            }

            e.Effect = DragDropEffects.Move;

            // DragEventArgs 给的是**屏幕坐标**，而 ListViewItem.Bounds 是**客户区坐标**：
            // 必须先换算再比，否则落点判据永远不成立（旧缺陷就是"怎么拖都掉到最后一行"）。
            _dropIndex = DropIndexFromScreenPoint(new Point(e.X, e.Y));
            DrawDropLine();
        };

        _list.DragLeave += (_, _) => ClearDropLine();

        _list.DragDrop += (_, e) =>
        {
            // 落点按**当前视图**画线（屏幕上看到的位置），但交给 MoveMacros 的是**落盘下标**：
            // 视图排序生效时这两者不是一回事，见 StoredDropTargetFromScreenPoint。
            int targetIndex = StoredDropTargetFromScreenPoint(new Point(e.X, e.Y));
            ClearDropLine();

            if (!CanReorder()) return;

            var ids = new List<string>();
            foreach (ListViewItem item in _list.SelectedItems)
            {
                if (item.Tag is string id) ids.Add(id);
            }

            if (ids.Count == 0) return;

            int moved = _draft.MoveMacros(ids, targetIndex);

            // 拖动成功后清除视图排序：否则那一行在排好序的视图里不会动，看着像没生效。
            _sortColumn = -1;
            _sortAscending = true;

            // 反馈：摘要行会跟着刷新（顺序变了，`#` 列也立刻重算）；未保存条数由主窗体的状态行显示。
            if (moved > 0) RefreshSummary();
        };

        var filters = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Theme.Scale(this, 30), WrapContents = false };
        filters.Controls.Add(new Label { Text = "搜索", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        filters.Controls.Add(_search);
        filters.Controls.Add(_currentOnly);
        filters.Controls.Add(new Label { Text = "分组", AutoSize = true, Padding = new Padding(12, 6, 4, 0) });
        filters.Controls.Add(_groupFilter);

        // 按钮分两行、不换行：一行放不下时会换行，而停靠高度只算一行 → 按钮互相压住。
        // 行宽交给容器（Dock=Fill），不要写固定宽度 —— 固定宽度在窄栏里会撑破父容器。
        var buttons = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0),
        };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        buttons.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        buttons.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        buttons.Controls.Add(Row(_add, _duplicate, _remove, _enable, _disable), 0, 0);
        buttons.Controls.Add(Row(_groupOn, _groupOff, _setGroup), 0, 1);

        Controls.Add(_list);
        Controls.Add(_summary);
        Controls.Add(buttons);
        Controls.Add(filters);

        _search.TextChanged += (_, _) =>
        {
            _draft.SearchText = _search.Text;
            RefreshList();
            RefreshSummary();      // 可见条数与"拖动门槛"提示都写在摘要行里，必须跟着过滤器更新
        };

        _currentOnly.CheckedChanged += (_, _) =>
        {
            _draft.CurrentAppSetOnly = _currentOnly.Checked;
            RefreshList();
            RefreshSummary();
        };

        _groupFilter.SelectedIndexChanged += (_, _) =>
        {
            if (_binding) return;
            _draft.GroupFilter = _groupFilter.SelectedIndex <= 0 ? "" : (_groupFilter.SelectedItem?.ToString() ?? "");
            RefreshList();
            RefreshSummary();
        };

        _list.ItemChecked += (_, e) =>
        {
            if (_binding) return;
            _draft.SetMacroEnabled((string)e.Item.Tag!, e.Item.Checked);
        };

        // 选中态变了 = **焦点行**变了（右栏显示"最后点的那一行"）。
        //
        // 为什么不用 SelectedIndexChanged：那个事件只说"选中集合变了"，集合里有几条、刚动的是哪一条
        // 都看不出来 —— 旧代码就是在这里写成"恰好一条才算选择，否则清空"，于是 Ctrl 点第二条的瞬间
        // 草稿的选择被清空，随后的同步把两行一起取消（"中间栏选不中第二条"的根因）。
        // ItemSelectionChanged 逐条报告"这一条刚被选中/取消"，那正好就是刚点下去的那一行。
        _list.ItemSelectionChanged += (_, e) =>
        {
            if (_binding) return;

            if (e.IsSelected && e.Item is ListViewItem selected)
            {
                // 刚被选中的行 = 最后点的那一行：焦点搬到它身上，别的选中行一个都不碰。
                _draft.SelectMacro((string?)selected.Tag);
                RefreshSummary();
                return;
            }

            // 被取消选中的那条：只有它原本是焦点行时才谈得上让位。
            ReconcileFocus();
        };

        _add.Click += (_, _) => AddMacro();
        _duplicate.Click += (_, _) => DuplicateMacro();
        _remove.Click += (_, _) => RemoveSelected();
        _enable.Click += (_, _) => SetSelectedEnabled(true);
        _disable.Click += (_, _) => SetSelectedEnabled(false);
        _groupOn.Click += (_, _) => SetFilteredGroupEnabled(true);
        _groupOff.Click += (_, _) => SetFilteredGroupEnabled(false);
        _setGroup.Click += (_, _) => PromptSetGroup();

        _draft.StructureChanged += RefreshView;

        SetupContextMenu();

        // 选择变化只对齐选中态（不重建列表：那正是"点一条宏就闪一下"的来源）
        _draft.SelectionChanged += SyncSelection;
    }

    /// <summary>一行按钮：不换行、宽度跟随容器（Dock=Fill），不要写死宽度。</summary>
    private FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            Height = Theme.Scale(this, 30),
            WrapContents = false,
            Margin = new Padding(0),
        };

        row.Controls.AddRange(controls);
        return row;
    }

    /// <summary>引擎下发的动作目录变了：刷新列表里的动作名。</summary>
    public void SetCatalog(Kmt.Contracts.Actions.ActionCatalogSnapshot? catalog)
    {
        _catalog = catalog;
        RefreshView();
    }

    public void RefreshView()
    {
        RefreshList();
        RefreshGroupFilter();
        RefreshSummary();
    }

    /// <summary>
    /// 只更新当前选中那一行的显示（输入框每敲一个字都会走到这里）。
    /// 现在走的是差量同步：算下来只有那一行的文字变了，于是**只有那一行重画**。
    /// </summary>
    public void RefreshSelectedRow() => RefreshList();

    /// <summary>
    /// 选择变了：可见宏的集合没变就只对齐选中态，不碰列表内容。
    /// 换了应用套时列表内容本身变了，才需要走一次同步（同步仍然是差量的，不会全清全加）。
    /// </summary>
    private void SyncSelection()
    {
        if (!string.Equals(_syncedAppSetId, _draft.SelectedAppSetId, StringComparison.OrdinalIgnoreCase))
        {
            RefreshView();
            return;
        }

        _binding = true;
        try
        {
            SyncFocusRow();
        }
        finally
        {
            _binding = false;
        }
    }

    /// <summary>
    /// 只**保证焦点行是选中且有焦点框的**，绝不取消别的行。
    ///
    /// 这条"只增不减"是本栏多选的根基：右栏永远显示焦点行，而批量操作作用在**整批选中行**上。
    /// 旧实现反过来做（不是焦点行的统统取消），于是任何一次刷新 —— 连打字都会走到这里 ——
    /// 都会把多选压成一条：表现就是"中间栏选不中第二条"、全选/反选当场塌成 0~1 条。
    /// </summary>
    private void SyncFocusRow()
    {
        string? focusId = _draft.SelectedMacroId;
        if (focusId is null) return;

        foreach (ListViewItem item in _list.Items)
        {
            if (!string.Equals((string?)item.Tag, focusId, StringComparison.OrdinalIgnoreCase)) continue;

            if (!item.Selected) item.Selected = true;
            if (!item.Focused) item.Focused = true;
            return;
        }
    }

    /// <summary>
    /// 焦点收敛：焦点行被取消选中（Ctrl 点掉的正是它）时让给**仍然选中的最后一行**，
    /// 一条都不剩就清空右栏；焦点行还选着就什么都不动 —— 取消别的行不该把焦点拽走。
    /// </summary>
    private void ReconcileFocus()
    {
        if (IsRowSelected(_draft.SelectedMacroId))
        {
            SyncFocusRow();
            RefreshSummary();
            return;
        }

        _draft.SelectMacro(LastSelectedId());
        RefreshSummary();
    }

    /// <summary>这条宏的行现在是选中的吗（不在可见行里 → 否）。</summary>
    private bool IsRowSelected(string? macroId)
    {
        if (macroId is null) return false;

        foreach (ListViewItem item in _list.Items)
        {
            if (string.Equals((string?)item.Tag, macroId, StringComparison.OrdinalIgnoreCase)) return item.Selected;
        }

        return false;
    }

    /// <summary>可见行里最后一条被选中的宏 id（空表示一条都没选中）。</summary>
    private string? LastSelectedId()
    {
        string? id = null;

        foreach (ListViewItem item in _list.Items)
        {
            if (item.Selected && item.Tag is string tag) id = tag;
        }

        return id;
    }

    /// <summary>批量改选中态之后的焦点收敛：原来那条还选中就留着，否则退到第一条可见选中行，没有就清空。</summary>
    private void KeepOrFallbackFocus(string? previousFocusId)
    {
        ListViewItem? target = null;

        foreach (ListViewItem item in _list.Items)
        {
            if (!item.Selected) continue;

            if (previousFocusId is not null &&
                string.Equals((string?)item.Tag, previousFocusId, StringComparison.OrdinalIgnoreCase))
            {
                target = item;
                break;
            }

            target ??= item;
        }

        _draft.SelectMacro(target?.Tag as string);
    }

    /// <summary>新建：焦点搬到新行上，选中集合**只留它一条**（否则下一步的批量操作会波及之前选中的那些）。</summary>
    private void AddMacro()
    {
        MacroEntry? added = _draft.AddMacro();
        if (added is not null) SelectOnlyRow(added.Id);
    }

    /// <summary>复制：只复制**焦点行**（右栏显示的那一条），但选中集合同样只留新行。</summary>
    private void DuplicateMacro()
    {
        if (_draft.SelectedMacro is null) return;

        _draft.DuplicateSelectedMacro();
        if (_draft.SelectedMacroId is { } copyId) SelectOnlyRow(copyId);
    }

    /// <summary>把选中集合压成"只有这一条"，并保证右栏编辑它。</summary>
    private void SelectOnlyRow(string macroId)
    {
        _binding = true;
        try
        {
            _list.SelectedItems.Clear();

            foreach (ListViewItem item in _list.Items)
            {
                if (!string.Equals((string?)item.Tag, macroId, StringComparison.OrdinalIgnoreCase)) continue;

                item.Selected = true;
                item.Focused = true;
                break;
            }
        }
        finally
        {
            _binding = false;
        }

        if (!string.Equals(_draft.SelectedMacroId, macroId, StringComparison.OrdinalIgnoreCase))
        {
            _draft.SelectMacro(macroId);
        }

        RefreshSummary();
    }

    /// <summary>宏 id → 它在当前应用套配置数组里的位置（`#` 列与排序的同值兜底都用它）。</summary>
    private Dictionary<string, int> StoredIndexMap()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        AppSetEntry? app = _draft.SelectedAppSet;
        if (app is null) return map;

        for (int i = 0; i < app.Macros.Count; i++) map[app.Macros[i].Id] = i;
        return map;
    }

    /// <summary>一条宏在列表里的八个格子（与 <see cref="ColumnTitles"/> 一一对应）。</summary>
    private string[] RowCells(MacroEntry macro, int storedIndex) => new[]
    {
        (storedIndex + 1).ToString(),                       // # 落盘顺序（1 起）
        macro.Enabled ? "✓" : "",
        macro.Name,
        macro.Trigger?.Hotkey ?? "",
        (macro.Trigger?.Mode ?? "all") == "all" ? "全按" : "顺序",
        ActionLabel(macro.Action?.Id),
        macro.Group ?? "",
        (macro.Trigger?.PartialMatch ?? true) ? "是" : "否",
    };

    /// <summary>视图排序用的键（列 → 可比较的文本）。</summary>
    private string SortKey(MacroEntry macro, int storedIndex, int column) => column switch
    {
        0 => storedIndex.ToString("D6"),                       // # 按落盘顺序
        1 => macro.Enabled ? "0" : "1",                        // 启用在前
        2 => macro.Name ?? "",
        3 => macro.Trigger?.Hotkey ?? "",
        4 => (macro.Trigger?.Mode ?? "all"),
        5 => ActionLabel(macro.Action?.Id),
        6 => macro.Group ?? "",
        7 => (macro.Trigger?.PartialMatch ?? true) ? "0" : "1",
        _ => "",
    };

    /// <summary>
    /// 现在允许拖动重排吗（使用者定的门槛）：**搜索为空 + 分组过滤＝全部 + 勾选「仅当前应用套」**。
    ///
    /// 只有这三个条件同时成立，可见行才**恰好等于**当前应用套的全部宏 —— 有行被藏起来、或混着别的
    /// 应用套的宏时，"拖到第 n 行之前"就是猜的，所以那种情况宁可禁用，并在摘要行里**逐条**说清缺哪个。
    ///
    /// **视图排序不影响能不能拖**（使用者复验时纠正过一次）：排序生效时"第 n 行"确实不等于配置里的
    /// 第 n 条，但那不等于不能拖 —— 落点按"你丢在哪一行前面"换算成那一行的**落盘位置**就是了
    /// （见 <see cref="StoredDropTargetFromScreenPoint"/>），松手后视图排序会自动清掉，改动立刻看得见。
    /// </summary>
    internal bool CanReorder() =>
        _search.Text.Trim().Length == 0 &&
        _groupFilter.SelectedIndex <= 0 &&
        _currentOnly.Checked;

    /// <summary>
    /// 门槛还缺哪几个条件（都满足时返回空串）。逐条点名而不是甩一句固定的话：
    /// 使用者要能一眼看出**现在**差哪一步。
    /// </summary>
    private string ReorderBlockReason()
    {
        var missing = new List<string>();

        if (_search.Text.Trim().Length > 0) missing.Add("清空搜索");
        if (_groupFilter.SelectedIndex > 0) missing.Add("分组设为全部");
        if (!_currentOnly.Checked) missing.Add("勾选「仅当前应用套」");

        return missing.Count == 0 ? "" : "；拖动排序需要：" + string.Join("、", missing);
    }

    /// <summary>
    /// 把鼠标 Y（**客户区坐标**）换成"插到第几行之前"（0..可见行数）—— 门槛满足时它同时就是落盘下标。
    ///
    /// 行的 <c>Bounds</c> 就是它在客户区里的矩形（会跟着滚动一起变），所以这里比的是客户区坐标；
    /// 落在行的下半才算"插到这一行之后"，正落中线算"插到这一行之前"。
    /// </summary>
    private int DropIndexFrom(int y)
    {
        for (int i = 0; i < _list.Items.Count; i++)
        {
            Rectangle bounds = _list.Items[i].Bounds;
            if (y <= bounds.Top + bounds.Height / 2) return i;
        }

        return _list.Items.Count;
    }

    /// <summary>
    /// **屏幕坐标** → 落点（插到第几行之前，按**当前视图**）。抽成方法是为了**能被自测直接调用**：
    /// DragOver/DragDrop 是原生控件在用户拖动时抛的事件，从外部触发不了，那样"落点对不对"
    /// 就只能靠人肉拖 —— 而这里恰好出过一个只差一次坐标换算的缺陷：直接拿 DragEventArgs.Y
    /// （屏幕坐标）去比 ListViewItem.Bounds（客户区坐标），判据永远不成立，
    /// 循环一路走到底、每次都返回 Items.Count（表现就是"怎么拖都掉到最后一行"，
    /// 插入线也永远画在最后一行下面）。见 <see cref="DropIndexFrom"/>。
    /// </summary>
    internal int DropIndexFromScreenPoint(Point screenPoint) =>
        DropIndexFrom(_list.PointToClient(screenPoint).Y);

    /// <summary>
    /// **屏幕坐标** → **落盘下标**（配置数组里的插入位置）—— 真正交给
    /// <see cref="ConfigDraft.MoveMacros"/> 的就是这个值。
    ///
    /// 没有视图排序时它等于 <see cref="DropIndexFromScreenPoint"/>；一旦按列头排过序，
    /// 视图顺序 ≠ 落盘顺序，直接把行号当配置下标用就会插错位置。这里按使用者的口径换算：
    /// **"丢在哪一行前面"＝插到那一行的落盘位置之前**（拖到列表末尾＝放到最后，交给 MoveMacros 夹取）。
    /// </summary>
    internal int StoredDropTargetFromScreenPoint(Point screenPoint)
    {
        int visual = DropIndexFromScreenPoint(screenPoint);
        if (visual >= _list.Items.Count) return int.MaxValue;

        if (_list.Items[visual].Tag is not string id) return int.MaxValue;
        return StoredIndexMap().TryGetValue(id, out int stored) ? stored : int.MaxValue;
    }

    /// <summary>画一条插入线提示落点（ListView 不是 OwnerDraw，所以直接在上面画，拖完擦掉）。</summary>
    private void DrawDropLine()
    {
        if (_dropIndex < 0 || _dropIndex > _list.Items.Count) return;

        using Graphics graphics = _list.CreateGraphics();
        int y = _dropIndex < _list.Items.Count
            ? _list.Items[_dropIndex].Bounds.Top
            : _list.Items.Count > 0
                ? _list.Items[_list.Items.Count - 1].Bounds.Bottom
                : 0;

        graphics.DrawLine(Pens.DodgerBlue, 0, y, _list.ClientSize.Width, y);
    }

    private void ClearDropLine()
    {
        if (_dropIndex < 0) return;

        _dropIndex = -1;
        _list.Invalidate();
    }

    /// <summary>
    /// 按列排序视图（点列头走这里；再点同一列翻转方向）。抽成方法是为了**能被自测直接调用** ——
    /// `ColumnClick` 是原生控件在用户点击时抛的事件，从外部触发不了，那样"能排序"就只能靠人眼看。
    /// </summary>
    internal void SortByColumn(int column)
    {
        if (column == _sortColumn) _sortAscending = !_sortAscending;
        else
        {
            _sortColumn = column;
            _sortAscending = true;
        }

        RefreshList();
        RefreshSummary();
    }

    /// <summary>清除视图排序（拖动重排之后调用：否则那一行在排好序的视图里不会动，看着像没生效）。</summary>
    public void ClearViewSort()
    {
        if (_sortColumn < 0) return;

        _sortColumn = -1;
        _sortAscending = true;
        RefreshList();
        RefreshSummary();
    }

    /// <summary>只写真正变了的格子：ListView 对同一文本的重复赋值也会触发重画。</summary>
    private static void SetCells(ListViewItem item, string[] cells)
    {
        for (int c = 0; c < cells.Length && c < item.SubItems.Count; c++)
        {
            if (!string.Equals(item.SubItems[c].Text, cells[c], StringComparison.Ordinal)) item.SubItems[c].Text = cells[c];
        }
    }

    /// <summary>
    /// **差量同步**列表：只增、只删、只改真正变了的那几行。
    ///
    /// 这里以前是"全清全加"。两个代价都很实在：
    ///  · 视觉上每次选择/每次打字都整块重画（实测反馈的"中间栏闪烁"）；
    ///  · 清空那一瞬间所有列表项都不挂在 ListView 上，辅助功能(UIA)正好遍历到就抛
    ///    「ListViewItem 未附加到 ListView 时，无法获取 accessibility 对象」。
    /// 差量同步把这两个一起解决：没变的行连碰都不碰。
    /// </summary>
    private void RefreshList()
    {
        _binding = true;
        try
        {
            _list.BeginUpdate();

            IReadOnlyList<MacroEntry> desired = _draft.VisibleMacros();

            // 选中集合先按宏 id 记一份。行的原生选中位挂在 ListView 上：一条行被摘下来再挂回去
            // （重排、增删、按名称排序时打字都会走到这条路）选中位就没了 —— 保存/刷新之后
            // "选中的还是那几条"靠这份快照恢复。换了应用套则是另一批宏，不沿用旧选中。
            List<string> selectedBefore = SelectedIdsInViewOrder();
            bool sameAppSet = string.Equals(_syncedAppSetId, _draft.SelectedAppSetId, StringComparison.OrdinalIgnoreCase);

            // `#` 列显示的是**落盘顺序**（配置数组里的位置），不是行号 —— 排序时它跟着行走，
            // 这样"看得见的样子"和"配置里的顺序"永远是两件事、且都看得见。
            Dictionary<string, int> storedIndex = StoredIndexMap();

            if (_sortColumn >= 0)
            {
                // 稳定排序：同值时按落盘顺序（LINQ 的 OrderBy 是稳定排序），升/降序都保持稳定。
                desired = desired
                    .OrderBy(macro => SortKey(macro, storedIndex.GetValueOrDefault(macro.Id, 0), _sortColumn),
                        StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(macro => storedIndex.GetValueOrDefault(macro.Id, 0))
                    .ToList();

                if (!_sortAscending) desired = desired.Reverse().ToList();
            }

            // 现有行按宏 id 建索引；同步过程中被"认领"的从表里移走，剩下的就是该删的。
            var existing = new Dictionary<string, ListViewItem>(StringComparer.OrdinalIgnoreCase);
            foreach (ListViewItem item in _list.Items)
            {
                if (item.Tag is string id) existing[id] = item;
            }

            for (int i = 0; i < desired.Count; i++)
            {
                MacroEntry macro = desired[i];
                string[] cells = RowCells(macro, storedIndex.GetValueOrDefault(macro.Id, 0));

                if (existing.Remove(macro.Id, out ListViewItem? item))
                {
                    SetCells(item, cells);
                    if (item.Index != i)
                    {
                        _list.Items.RemoveAt(item.Index);
                        _list.Items.Insert(i, item);
                    }
                }
                else
                {
                    item = new ListViewItem(cells[0]) { Tag = macro.Id, ToolTipText = macro.Id };
                    for (int c = 1; c < cells.Length; c++) item.SubItems.Add(cells[c]);
                    _list.Items.Insert(i, item);
                }

                if (item.Checked != macro.Enabled) item.Checked = macro.Enabled;
            }

            foreach (ListViewItem stale in existing.Values) _list.Items.Remove(stale);

            if (sameAppSet) RestoreSelection(selectedBefore);
            SyncFocusRow();
            _syncedAppSetId = _draft.SelectedAppSetId;
        }
        finally
        {
            _list.EndUpdate();
            _binding = false;
        }
    }

    private void RefreshGroupFilter()
    {
        _binding = true;
        try
        {
            AppSetEntry? app = _draft.SelectedAppSet;
            string current = _draft.GroupFilter;

            _groupFilter.Items.Clear();
            _groupFilter.Items.Add("(全部分组)");
            if (app is not null)
            {
                foreach (string group in PresetEditor.Groups(app).Where(g => g.Length > 0)) _groupFilter.Items.Add(group);
                _groupFilter.Items.Add("(未分组)");
            }

            int index = current.Length == 0 ? 0 : _groupFilter.Items.IndexOf(current);
            _groupFilter.SelectedIndex = index >= 0 ? index : 0;
        }
        finally
        {
            _binding = false;
        }
    }

    private void RefreshSummary()
    {
        AppSetEntry? app = _draft.SelectedAppSet;
        if (app is null)
        {
            _summary.Text = "";
            return;
        }

        int total = app.Macros.Count;
        int enabled = app.Macros.Count(m => m.Enabled);
        int visible = _list.Items.Count;

        _summary.Text = $"应用套「{app.Name}」：{enabled}/{total} 启用" +
                        (visible != total ? $"（当前显示 {visible} 条，受搜索/分组过滤影响）" : "") +
                        SelectionSummary() +
                        (app.IsDefault ? "；默认应用套不参与进程名匹配" : "") +
                        (_sortColumn >= 0
                            ? $"；按「{ColumnTitles[_sortColumn]}」排序（仅视图，点 # 列回到落盘顺序）"
                            : "") +
                        ReorderBlockReason() +
                        (_lastAction is null ? "" : $"；{_lastAction}");
    }

    /// <summary>
    /// 选中了几条、以及右栏正在编辑哪一条（焦点行）。
    ///
    /// 这两件事在多选之后必须**都能看见**：批量操作（删除/启停/移动）作用在整批选中行上，
    /// 而右栏的表单只改焦点那一条 —— 不写出来，用户会以为"右栏显示的这条就是要被批量删掉的那条"。
    /// </summary>
    private string SelectionSummary()
    {
        int count = _list.SelectedItems.Count;
        if (count == 0) return "";

        string? focusName = _draft.SelectedMacroId is { } focusId ? _draft.FindMacro(focusId)?.Name : null;

        return $"；已选中 {count} 条" +
               (string.IsNullOrEmpty(focusName) ? "" : $"；右侧编辑：{focusName}");
    }

    /// <summary>
    /// 右键菜单：列表是唯一入口 —— 底部按钮只能点，多选之后要能按右键批量操作。
    ///
    /// 两个约定（边界第四节）：
    ///  · **空白处右键**只放行 新建 / 全选 / 反选（其余项没有作用对象）；
    ///  · 右键点在**未选中的行**上时先把它选中（Windows 资源管理器的习惯），否则"对着这条右键、
    ///    结果动的是别的那几条"会非常难解释。
    /// </summary>
    private void SetupContextMenu()
    {
        _menu.Items.Add(MenuItem("新建", AddMacro));
        _menu.Items.Add(MenuItem("复制", DuplicateMacro, needsRow: true));
        _menu.Items.Add(MenuItem("删除", RemoveSelected, needsRow: true));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(MenuItem("全选（可见）", SelectAllVisible));
        _menu.Items.Add(MenuItem("反选（可见）", InvertSelected));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(MenuItem("启用选中", () => SetSelectedEnabled(true), needsRow: true));
        _menu.Items.Add(MenuItem("停用选中", () => SetSelectedEnabled(false), needsRow: true));
        _menu.Items.Add(MenuItem("设置分组…", PromptSetGroup, needsRow: true));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(MenuItem("上移", () => MoveSelection(-1), needsRow: true));
        _menu.Items.Add(MenuItem("下移", () => MoveSelection(1), needsRow: true));
        _menu.Items.Add(MenuItem("置顶", () => MoveSelectionTo(0), needsRow: true));
        _menu.Items.Add(MenuItem("置底", () => MoveSelectionTo(int.MaxValue), needsRow: true));

        _menu.Opening += (_, _) =>
        {
            bool hasRow = _menuOnRow && _list.SelectedItems.Count > 0;

            foreach (ToolStripItem item in _menu.Items)
            {
                if (item is ToolStripMenuItem menuItem && menuItem.Tag is true) menuItem.Enabled = hasRow;
            }
        };

        _list.ContextMenuStrip = _menu;
        _list.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;

            ListViewItem? hit = _list.GetItemAt(e.X, e.Y);
            _menuOnRow = hit is not null;

            if (hit is null || hit.Selected) return;

            // 点在**未选中的行**上：先把它单独选中（Windows 资源管理器的习惯）——
            // 对着这一条右键，动的就该是这一条，而不是别处那几条。
            _binding = true;
            try
            {
                _list.SelectedItems.Clear();
                hit.Selected = true;
                hit.Focused = true;
            }
            finally
            {
                _binding = false;
            }

            _draft.SelectMacro((string?)hit.Tag);
            RefreshSummary();
        };
    }

    private static ToolStripMenuItem MenuItem(string text, Action action, bool needsRow = false)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += (_, _) => action();

        // 用 Tag 记"这一项需要选中行"：Opening 里统一按它开关，不用逐个字段维护。
        if (needsRow) item.Tag = true;
        return item;
    }

    /// <summary>全选：只作用于**当前可见的行**（受搜索、分组过滤、仅当前应用套影响）。</summary>
    private void SelectAllVisible()
    {
        string? focusBefore = _draft.SelectedMacroId;

        // 批量改选中态一律在 _binding 里做：否则每改一行都会当成"用户点了这一行"，
        // 焦点会在整批行之间乱跳（而且第 2 行起会把第 1 行当成"刚点的那一行"）。
        _binding = true;
        try
        {
            foreach (ListViewItem item in _list.Items) item.Selected = true;
        }
        finally
        {
            _binding = false;
        }

        // 焦点：原来那条还选中就留着它（全选之后它一定还在），否则退到第一条可见选中行。
        KeepOrFallbackFocus(focusBefore);

        _lastAction = $"已选中 {_list.Items.Count} 条（可见）";
        RefreshSummary();
    }

    /// <summary>反选：同样只作用于可见行 —— 被过滤隐藏的宏不该被"看不见的操作"改到。</summary>
    private void InvertSelected()
    {
        string? focusBefore = _draft.SelectedMacroId;

        _binding = true;
        try
        {
            foreach (ListViewItem item in _list.Items) item.Selected = !item.Selected;
        }
        finally
        {
            _binding = false;
        }

        // 焦点行被反选掉时退到第一条可见选中行；一条不剩就清空右栏。
        KeepOrFallbackFocus(focusBefore);

        _lastAction = $"已反选（当前选中 {_list.SelectedItems.Count} 条）";
        RefreshSummary();
    }

    /// <summary>当前选中的宏 id，按**视图顺序**（快照/恢复选中集合用它）。</summary>
    private List<string> SelectedIdsInViewOrder() =>
        _list.SelectedItems
            .Cast<ListViewItem>()
            .Select(item => (string)item.Tag!)
            .ToList();

    /// <summary>按宏 id 恢复选中集合（已经不在列表里的 id 自然跳过）。</summary>
    private void RestoreSelection(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return;

        var wanted = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);

        foreach (ListViewItem item in _list.Items)
        {
            bool shouldSelect = item.Tag is string id && wanted.Contains(id);
            if (item.Selected != shouldSelect) item.Selected = shouldSelect;
        }
    }

    /// <summary>选中的宏 id，按**落盘顺序**排列（块移动要按配置里的先后）。</summary>
    private List<string> SelectedIdsInStoredOrder()
    {
        Dictionary<string, int> stored = StoredIndexMap();

        return _list.SelectedItems
            .Cast<ListViewItem>()
            .Select(item => (string)item.Tag!)
            .Where(id => stored.ContainsKey(id))
            .OrderBy(id => stored[id])
            .ToList();
    }

    /// <summary>上移（-1）/ 下移（+1）：整体挪一格，按落盘顺序算目标位置（与视图排序/过滤无关）。</summary>
    private void MoveSelection(int delta)
    {
        List<string> ids = SelectedIdsInStoredOrder();
        if (ids.Count == 0) return;

        Dictionary<string, int> stored = StoredIndexMap();
        int first = ids.Min(id => stored[id]);
        int last = ids.Max(id => stored[id]);

        int target = delta < 0 ? first - 1 : last + 2;
        ApplyMove(ids, target, delta < 0 ? "上移" : "下移");
    }

    private void MoveSelectionTo(int target)
    {
        List<string> ids = SelectedIdsInStoredOrder();
        if (ids.Count == 0) return;

        ApplyMove(ids, target, target == 0 ? "置顶" : "置底");
    }

    private void ApplyMove(List<string> ids, int targetIndex, string what)
    {
        int moved = _draft.MoveMacros(ids, targetIndex);

        // 顺序改了、视图排序还在的话，那一行在屏幕上不会动（看起来像没生效）—— 一并清掉。
        if (moved > 0)
        {
            _sortColumn = -1;
            _sortAscending = true;
        }

        _lastAction = moved > 0 ? $"已{what} {moved} 条（按 Ctrl+S 保存）" : null;
        RefreshSummary();
    }

    private void SetSelectedEnabled(bool enabled)
    {
        int before = _list.SelectedItems.Count;
        SetSelectedEnabledCore(enabled);

        _lastAction = before > 0 ? $"已{(enabled ? "启用" : "停用")} {before} 条" : null;
        RefreshSummary();
    }

    private void SetSelectedEnabledCore(bool enabled)
    {
        // 先取 id 快照：每改一条都会走一次结构刷新（列表是差量同步，行的挂载会动），
        // 边遍历控件的选中集合边让它变是在赌枚举器的实现。
        foreach (string id in SelectedIdsInViewOrder()) _draft.SetMacroEnabled(id, enabled);
    }

    private void SetFilteredGroupEnabled(bool enabled)
    {
        string group = _draft.GroupFilter;
        if (group.Length == 0)
        {
            MessageBox.Show("先在「分组」里选一个分组，再整组启用/停用。", "KMT",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _draft.SetGroupEnabled(group, enabled);
    }

    /// <summary>
    /// 右键「设置分组…」：作用在**整批选中行**上（和 启用/停用/删除/移动 同类）。
    ///
    /// 旧实现只改焦点那一条 —— 多选之后对着五条点"设置分组"，只有右栏显示的那条变了，
    /// 另外四条原地不动，看起来像"功能坏了"。默认值取"这批共同的分组"（各不相同就留空）。
    /// </summary>
    private void PromptSetGroup()
    {
        List<string> ids = SelectedIdsInViewOrder();
        if (ids.Count == 0)
        {
            MessageBox.Show("先选中一条宏。", "KMT", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string title = ids.Count > 1 ? $"设置分组（{ids.Count} 条）" : "设置分组";
        string? entered = Prompt.Input(title, "分组名（留空表示不分组）", CommonGroupOf(ids));
        if (entered is null) return;

        ApplyGroupToSelection(entered);
    }

    /// <summary>
    /// 把分组写到选中的这批宏上（不弹框，自测直接调这个入口）。
    /// 返回值＝真正被改动的条数，摘要行据此报数。
    /// </summary>
    internal int ApplyGroupToSelection(string? group)
    {
        List<string> ids = SelectedIdsInViewOrder();
        if (ids.Count == 0) return 0;

        int changed = _draft.SetMacroGroup(ids, group);

        string name = string.IsNullOrWhiteSpace(group) ? "（不分组）" : $"「{group}」";
        _lastAction = changed > 0 ? $"已把 {changed} 条宏设为分组{name}" : null;
        RefreshSummary();
        return changed;
    }

    /// <summary>这批宏共同的分组（有一条不同就返回空串＝"不分组"），用作弹框里的默认值。</summary>
    private string CommonGroupOf(IReadOnlyList<string> ids)
    {
        string? common = null;

        foreach (string id in ids)
        {
            string? group = _draft.FindMacro(id)?.Group ?? "";
            if (common is null) { common = group; continue; }
            if (!string.Equals(common, group, StringComparison.Ordinal)) return "";
        }

        return common ?? "";
    }

    private void RemoveSelected()
    {
        // 删除作用在**整批选中行**上（与其它批量操作一致），id 先取快照再逐条删：
        // 每删一条都会触发结构刷新，边遍历控件的选中集合边删是在赌枚举器的实现。
        List<string> ids = SelectedIdsInViewOrder();
        if (ids.Count == 0) return;

        if (ids.Count > 1)
        {
            DialogResult answer = MessageBox.Show($"删除选中的 {ids.Count} 条宏？", "KMT",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
            if (answer != DialogResult.OK) return;
        }

        foreach (string id in ids)
        {
            _draft.SelectMacro(id);
            _draft.RemoveSelectedMacro();
        }

        // 删完之后的焦点：剩下的选中行里最后一条；一条都不剩就清空右栏。
        _draft.SelectMacro(LastSelectedId());
        RefreshSummary();
    }

    /// <summary>
    /// 动作显示名：**取自引擎下发的目录**，界面不再维护一张硬编码的动作名表
    /// （旧版这里列着七个内置动作的中文名，插件新增的动作一个都显示不出来）。
    /// 目录里没有的 id 原样显示，并在末尾标"待迁移/未安装"。
    /// </summary>
    internal string ActionLabel(string? actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId)) return "(无)";

        Kmt.Contracts.Actions.ActionDescriptor? descriptor = _catalog?.Find(actionId);
        if (descriptor is not null) return descriptor.DisplayName;

        return _catalog is null ? actionId : $"{actionId}（不在目录里）";
    }
}
